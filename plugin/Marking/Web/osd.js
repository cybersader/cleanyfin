(() => {
  'use strict';

  if (window.__cleanyfinOsdLoaded) return;
  window.__cleanyfinOsdLoaded = true;

  const TICKS_PER_MS = 10000;
  const STALE_MS = 60_000;
  const REACTION_MS = 5000;
  const AFTER_MS = 1500;
  const MAX_WINDOW_MS = 600_000;
  const TOAST_MS = 4500;
  const SVG_NS = 'http://www.w3.org/2000/svg';

  const state = {
    authKey: '',
    me: null,
    mePending: null,
    meRetryAfter: 0,
    spanStart: null,
    busy: false,
    toastTimer: 0,
    toastHovered: false,
    syncQueued: false,
  };

  const muteState = {
    video: null,
    videoSrc: '',
    authKey: '',
    itemId: '',
    resolvedFromSession: false,
    lastSessionCheckAt: 0,
    startOffsetMs: 0,
    runtimeMs: 0,
    mutes: [],
    loadSeq: 0,
    retryTimer: 0,
    pollTimer: 0,
    autoMuted: false,
    userWantsMuted: false,
    expectedMuted: null,
    listeners: null,
  };

  function parseVideoMediaInfo(src) {
    const text = String(src ?? '');
    if (!text) return { itemId: '', startOffsetMs: 0 };
    const idMatch = text.match(/\/videos\/([0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\//i);
    const itemId = idMatch ? idMatch[1].replace(/-/g, '').toLowerCase() : '';
    const ticksMatch = text.match(/[?&]StartTimeTicks=(\d+)/i);
    const startOffsetMs = ticksMatch ? Math.max(0, Math.round(Number(ticksMatch[1]) / TICKS_PER_MS)) : 0;
    return { itemId, startOffsetMs };
  }

  function computePlaybackPositionMs(video, startOffsetMs, runtimeMs) {
    if (!video || !Number.isFinite(video.currentTime)) return null;
    let posMs = Math.max(0, video.currentTime * 1000);
    if (startOffsetMs > 0) {
      if (!Number.isFinite(video.duration)) {
        // Progressive FFmpeg transcodes frequently expose Infinity/NaN duration with a zero-based currentTime.
        posMs += startOffsetMs;
      } else if (runtimeMs > 0) {
        const margin = Math.min(2000, startOffsetMs / 2);
        if (video.duration * 1000 < runtimeMs - margin) {
          posMs += startOffsetMs;
        }
      }
    }
    return posMs;
  }

  function isPositionInMuteSpan(mutes, posMs) {
    if (!Array.isArray(mutes) || mutes.length === 0 || posMs === null || !Number.isFinite(posMs)) return false;
    let lo = 0;
    let hi = mutes.length - 1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      const span = mutes[mid];
      if (posMs < span.startMs) {
        hi = mid - 1;
      } else if (posMs >= span.endMs) {
        lo = mid + 1;
      } else {
        return true;
      }
    }
    return false;
  }

  function normalizeMuteSpans(raw) {
    if (!Array.isArray(raw)) return [];
    const cleaned = [];
    for (const s of raw) {
      if (!s || typeof s.startMs !== 'number' || typeof s.endMs !== 'number') continue;
      if (!Number.isFinite(s.startMs) || !Number.isFinite(s.endMs) || s.endMs <= s.startMs || s.startMs < 0) continue;
      cleaned.push({ startMs: s.startMs, endMs: s.endMs });
    }
    if (cleaned.length <= 1) return cleaned;
    cleaned.sort((a, b) => (a.startMs - b.startMs) || (a.endMs - b.endMs));
    // Merge overlapping or touching spans so binary search in isPositionInMuteSpan is always exact.
    const merged = [cleaned[0]];
    for (let i = 1; i < cleaned.length; i++) {
      const prev = merged[merged.length - 1];
      const next = cleaned[i];
      if (next.startMs <= prev.endMs) {
        if (next.endMs > prev.endMs) prev.endMs = next.endMs;
      } else {
        merged.push(next);
      }
    }
    return merged;
  }

  // Position to stamp on a mark. Prefer this page's own <video> clock. Otherwise use the session position as reported:
  // Jellyfin already advances PlayState.PositionTicks by +1 s/s without updating LastPlaybackCheckIn, so adding the
  // check-in age on top would count the elapsed time twice.
  function resolveMarkPosition(session, playerClock) {
    const fromPlayer = Boolean(playerClock && playerClock.itemId === session.itemId.toLowerCase());
    let atMs = Math.max(0, Math.round(fromPlayer ? playerClock.posMs : session.sessionPositionMs));
    if (session.runtimeMs && atMs > session.runtimeMs) atMs = session.runtimeMs;
    return { atMs, reportAgeMs: fromPlayer ? 0 : session.reportAgeMs };
  }

  window.__cleanyfinMuteCore = {
    parseVideoMediaInfo,
    computePlaybackPositionMs,
    resolveMarkPosition,
    isPositionInMuteSpan,
    normalizeMuteSpans,
  };

  function sanitizeHeaderValue(value) {
    return String(value ?? '').replace(/[\r\n"\\\x00-\x1f\x7f]/g, '').slice(0, 200);
  }

  function clampWindow(ms) {
    return Math.min(MAX_WINDOW_MS, Math.max(0, Math.round(ms)));
  }

  function toRef(text) {
    const cleaned = String(text ?? '').replace(/[^A-Za-z0-9:._-]/g, '');
    return /^[A-Za-z0-9]/.test(cleaned) ? cleaned.slice(0, 256) : `x${cleaned}`.slice(0, 256);
  }

  function newCaptureRef(nowMs) {
    const bytes = new Uint8Array(4);
    if (window.crypto && window.crypto.getRandomValues) {
      window.crypto.getRandomValues(bytes);
    } else {
      for (let i = 0; i < bytes.length; i++) bytes[i] = Math.floor(Math.random() * 256);
    }
    const num = ((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]) >>> 0;
    const tail = num.toString(36).padStart(6, '0').slice(-6);
    return `cap:${nowMs.toString(36)}${tail}`;
  }

  function fmt(ms) {
    const s = Math.floor(Math.max(0, ms) / 1000);
    const hh = Math.floor(s / 3600);
    const mm = String(Math.floor((s % 3600) / 60)).padStart(2, '0');
    const ss = String(s % 60).padStart(2, '0');
    return hh > 0 ? `${hh}:${mm}:${ss}` : `${mm}:${ss}`;
  }

  function getApi() {
    const api = window.ApiClient;
    if (!api || typeof api.accessToken !== 'function' || typeof api.getUrl !== 'function') return null;
    const token = api.accessToken();
    const userId = typeof api.getCurrentUserId === 'function' ? api.getCurrentUserId() : '';
    if (!token || !userId) return null;
    const deviceId = typeof api.deviceId === 'function' ? api.deviceId() : 'jellyfin-web';
    const appName = typeof api.appName === 'function' ? api.appName() : 'Jellyfin Web';
    const deviceName = typeof api.deviceName === 'function' ? api.deviceName() : appName;
    const appVersion = typeof api.appVersion === 'function' ? api.appVersion() : '10.11.0';
    return {
      api,
      token,
      userId: String(userId).replace(/-/g, ''),
      deviceId: String(deviceId || ''),
      appName: String(appName || 'Jellyfin Web'),
      deviceName: String(deviceName || 'Browser'),
      appVersion: String(appVersion || '10.11.0'),
    };
  }

  function authHeader(ctx) {
    // Reuse Jellyfin Web's own Client/Device/Version so Jellyfin's AuthorizationContext never overwrites
    // the browser's stored device entry in Dashboard > Devices on alternating requests.
    if (typeof ctx.api.getAuthorizationHeader === 'function') {
      const nativeHeader = ctx.api.getAuthorizationHeader();
      if (nativeHeader && /Token=/.test(nativeHeader)) return nativeHeader;
    }
    return `MediaBrowser Client="${sanitizeHeaderValue(ctx.appName)}", Device="${sanitizeHeaderValue(ctx.deviceName)}", DeviceId="${sanitizeHeaderValue(ctx.deviceId)}", Version="${sanitizeHeaderValue(ctx.appVersion)}", Token="${sanitizeHeaderValue(ctx.token)}"`;
  }

  async function apiFetch(ctx, relativePath, options = {}) {
    const headers = { Authorization: authHeader(ctx) };
    let body;
    if (options.body !== undefined) {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(options.body);
    }
    const url = ctx.api.getUrl(relativePath);
    const res = await fetch(url, { method: options.method || 'GET', headers, body });
    const text = await res.text();
    let parsed = null;
    try { parsed = text ? JSON.parse(text) : null; } catch { parsed = null; }
    return {
      status: res.status,
      body: parsed,
      dateHeader: res.headers.get('Date'),
      refusal: res.headers.get('X-Cleanyfin-Refusal') || parsed?.refusal || null,
    };
  }

  async function ensureMe(ctx) {
    const key = `${ctx.userId}:${ctx.token}`;
    if (state.authKey === key && state.me) return state.me;
    if (state.authKey === key && state.mePending) return state.mePending;
    if (state.authKey === key && Date.now() < state.meRetryAfter) return null;
    state.authKey = key;
    state.me = null;
    state.mePending = apiFetch(ctx, 'Cleanyfin/marking/me')
      .then((res) => {
        if (state.authKey !== key) return null;
        if (res.status === 200 && res.body) {
          state.me = res.body;
          return state.me;
        }
        if (res.status === 403) {
          state.me = { mayMark: false };
          return state.me;
        }
        // Transient error (401 during token refresh or 5xx during restart): retry later.
        state.meRetryAfter = Date.now() + 5000;
        return null;
      })
      .catch(() => {
        if (state.authKey === key) state.meRetryAfter = Date.now() + 5000;
        return null;
      })
      .finally(() => {
        if (state.authKey === key) state.mePending = null;
      });
    return state.mePending;
  }

  function getActiveOsdPage() {
    const page = document.getElementById('videoOsdPage');
    if (!page || page.classList.contains('hide')) return null;
    return page;
  }

  function svgIcon(paths) {
    const svg = document.createElementNS(SVG_NS, 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('class', 'cleanyfin-osd-icon');
    for (const d of paths) {
      const p = document.createElementNS(SVG_NS, 'path');
      p.setAttribute('d', d);
      p.setAttribute('fill', 'currentColor');
      svg.appendChild(p);
    }
    return svg;
  }

  function getToastHost() {
    return document.fullscreenElement || getActiveOsdPage() || document.body;
  }

  function ensureToast() {
    let toast = document.getElementById('cleanyfinOsdToast');
    const host = getToastHost();
    if (!toast) {
      toast = document.createElement('div');
      toast.id = 'cleanyfinOsdToast';
      toast.className = 'cleanyfin-osd-toast';
      toast.setAttribute('role', 'status');
      toast.setAttribute('aria-live', 'polite');

      const text = document.createElement('span');
      text.className = 'cleanyfin-osd-toast-text';

      const link = document.createElement('a');
      link.className = 'cleanyfin-osd-toast-link';
      link.target = '_blank';
      link.rel = 'noopener noreferrer';
      link.textContent = 'Review';
      link.hidden = true;
      link.addEventListener('click', (e) => e.stopPropagation());

      toast.append(text, link);
      toast.addEventListener('mouseenter', () => {
        state.toastHovered = true;
        window.clearTimeout(state.toastTimer);
      });
      toast.addEventListener('mouseleave', () => {
        state.toastHovered = false;
        scheduleToastHide();
      });
    }
    if (host && toast.parentElement !== host) host.appendChild(toast);
    return toast;
  }

  function scheduleToastHide() {
    window.clearTimeout(state.toastTimer);
    if (state.toastHovered) return;
    state.toastTimer = window.setTimeout(() => {
      const toast = document.getElementById('cleanyfinOsdToast');
      if (toast) toast.dataset.visible = 'false';
    }, TOAST_MS);
  }

  function showToast(message, tone = 'ok', reviewUrl = '') {
    const toast = ensureToast();
    const text = toast.querySelector('.cleanyfin-osd-toast-text');
    const link = toast.querySelector('.cleanyfin-osd-toast-link');
    text.textContent = message;
    toast.dataset.tone = tone;
    if (reviewUrl) {
      link.href = reviewUrl;
      link.hidden = false;
    } else {
      link.removeAttribute('href');
      link.hidden = true;
    }
    toast.dataset.visible = 'true';
    scheduleToastHide();
  }

  function updateSpanUi() {
    const btn = document.getElementById('cleanyfinOsdSpanBtn');
    if (!btn) return;
    const open = Boolean(state.spanStart);
    btn.dataset.recording = open ? 'true' : 'false';
    btn.setAttribute('aria-pressed', open ? 'true' : 'false');
    btn.title = open
      ? `Stop scene span started at ${fmt(state.spanStart.atMs)} (Shift+S)`
      : 'Start scene span for Cleanyfin (Shift+S)';
    btn.setAttribute('aria-label', open ? 'Stop scene span for Cleanyfin' : 'Start scene span for Cleanyfin');
    const badge = btn.querySelector('.cleanyfin-osd-badge');
    if (badge) badge.textContent = open ? fmt(state.spanStart.atMs) : '';
  }

  function setButtonsBusy(busy) {
    state.busy = busy;
    for (const id of ['cleanyfinOsdMarkBtn', 'cleanyfinOsdSpanBtn']) {
      const btn = document.getElementById(id);
      if (btn) btn.disabled = busy;
    }
  }

  function flashMarkButton() {
    const btn = document.getElementById('cleanyfinOsdMarkBtn');
    if (!btn) return;
    btn.dataset.flash = 'ok';
    window.setTimeout(() => {
      if (btn.dataset.flash === 'ok') delete btn.dataset.flash;
    }, 900);
  }

  function buildReviewUrl(ctx, itemId, atMs, captureRef) {
    const qs = new URLSearchParams({
      item: itemId,
      at: String(Math.max(0, Math.round(atMs))),
    });
    if (captureRef) qs.set('capture', captureRef);
    return `${ctx.api.getUrl('Cleanyfin/marking/review')}?${qs.toString()}`;
  }

  function readPlayerClock() {
    const v = muteState.video;
    if (!v || !muteState.itemId || v !== findActiveVideoElement()) return null;
    if ((v.currentSrc || v.src || '') !== muteState.videoSrc) return null;
    // Without a runtime, a finite-duration offset stream cannot be told apart from a full-length one.
    if (muteState.startOffsetMs > 0 && !muteState.runtimeMs && Number.isFinite(v.duration)) return null;
    const posMs = computePlaybackPositionMs(v, muteState.startOffsetMs, muteState.runtimeMs);
    return posMs === null ? null : { itemId: muteState.itemId, posMs };
  }

  async function resolveCurrentSession(ctx) {
    // Read the player before the network round trip so the mark lands where the viewer pressed.
    const playerClock = readPlayerClock();
    let sessions = [];
    let serverDateHeader = null;
    if (ctx.deviceId) {
      const byDevice = await apiFetch(ctx, `Sessions?DeviceId=${encodeURIComponent(ctx.deviceId)}`);
      if (byDevice.status === 200 && Array.isArray(byDevice.body)) {
        sessions = byDevice.body;
        serverDateHeader = byDevice.dateHeader;
      }
    }
    if (sessions.length === 0) {
      const all = await apiFetch(ctx, 'Sessions?activeWithinSeconds=960');
      if (all.status !== 200 || !Array.isArray(all.body)) {
        return { error: `Could not read playback session (HTTP ${all.status}).` };
      }
      sessions = all.body;
      serverDateHeader = all.dateHeader;
    }

    const ownPlaying = sessions.filter(
      (s) => s && s.NowPlayingItem && String(s.UserId || '').replace(/-/g, '') === ctx.userId,
    );
    let active = ctx.deviceId ? ownPlaying.find((s) => s.DeviceId === ctx.deviceId) : null;
    if (!active) {
      if (ownPlaying.length === 1) {
        active = ownPlaying[0];
      } else if (ownPlaying.length > 1) {
        return { error: 'Multiple Jellyfin players are active — use /cleanyfin to pick which one.' };
      } else {
        return { error: 'Playback session not reported yet — try again in a second.' };
      }
    }

    // Use the server's Date header for check-in age so browser-vs-server clock skew cannot shift marks
    // or cause false stale-session refusals. Fall back to browser clock only if Date is absent.
    const parsedServerDate = serverDateHeader ? Date.parse(serverDateHeader) : NaN;
    const nowMs = Number.isFinite(parsedServerDate) ? parsedServerDate : Date.now();
    const checkIn = active.LastPlaybackCheckIn ? Date.parse(active.LastPlaybackCheckIn) : NaN;
    const reportedAtMs = Number.isFinite(checkIn) && checkIn <= nowMs ? checkIn : nowMs;
    const reportAgeMs = Math.max(0, nowMs - reportedAtMs);
    if (reportAgeMs > STALE_MS) {
      return { error: 'Playback position is stale — try again in a second.' };
    }

    const sessionPositionMs = Math.max(0, Math.round((active.PlayState?.PositionTicks ?? 0) / TICKS_PER_MS));
    const paused = Boolean(active.PlayState?.IsPaused);
    const runtimeTicks = active.NowPlayingItem.RunTimeTicks;
    const runtimeMs = typeof runtimeTicks === 'number' && runtimeTicks > 0
      ? Math.round(runtimeTicks / TICKS_PER_MS)
      : null;

    const itemId = String(active.NowPlayingItem.Id || '').replace(/-/g, '');
    if (!itemId) return { error: 'Current item id is unavailable.' };
    const position = resolveMarkPosition({ itemId, sessionPositionMs, reportAgeMs, runtimeMs }, playerClock);

    return {
      nowMs,
      itemId,
      itemName: active.NowPlayingItem.Name || 'current video',
      atMs: position.atMs,
      runtimeMs: runtimeMs || 0,
      reportAgeMs: position.reportAgeMs,
      observed: {
        sessionPositionMs,
        reportedAt: new Date(reportedAtMs).toISOString(),
        paused,
      },
    };
  }

  function friendlyRefusal(res) {
    const code = res.refusal || `HTTP ${res.status}`;
    if (code === 'FilteredItemNotSupported') return 'Cannot mark a filtered copy — open the original title.';
    if (code === 'NotPermitted' || code === 'UnknownMember') return 'Your account does not have permission to mark.';
    if (res.status === 401) return 'Session expired — reload Jellyfin to mark.';
    return `Could not save mark (${code}).`;
  }

  async function submitCapture(ctx, me, capture, itemName) {
    const res = await apiFetch(ctx, 'Cleanyfin/marking/captures', { method: 'POST', body: capture });
    if (res.status === 201 || res.status === 200) {
      const reviewUrl = buildReviewUrl(ctx, capture.target.itemId, capture.atMs, capture.ref);
      if (capture.kind === 'span') {
        showToast(`Scene ${fmt(capture.atMs)} to ${fmt(capture.endAtMs)} saved for review`, 'ok', reviewUrl);
      } else {
        flashMarkButton();
        showToast(`Marked ${fmt(capture.atMs)} in ${itemName} for review`, 'ok', reviewUrl);
      }
      return true;
    }
    showToast(friendlyRefusal(res), 'error');
    return false;
  }

  async function handleMarkMoment() {
    if (state.busy) return;
    const ctx = getApi();
    if (!ctx) return;
    setButtonsBusy(true);
    try {
      const me = await ensureMe(ctx);
      if (!me || !me.mayMark || !me.serverRef || !me.user) {
        unmountControls();
        return;
      }
      const pos = await resolveCurrentSession(ctx);
      if (pos.error) {
        showToast(pos.error, 'error');
        return;
      }
      const capture = {
        captureVersion: 1,
        ref: newCaptureRef(pos.nowMs),
        capturedAt: new Date(pos.nowMs).toISOString(),
        author: toRef(me.user),
        surface: 'hotkey',
        target: {
          serverRef: toRef(me.serverRef),
          itemId: toRef(pos.itemId),
          mediaSourceId: toRef(pos.itemId),
        },
        clock: { kind: 'source' },
        kind: 'point',
        atMs: pos.atMs,
        window: {
          beforeMs: clampWindow(REACTION_MS + pos.reportAgeMs),
          afterMs: AFTER_MS,
        },
        observed: pos.observed,
      };
      await submitCapture(ctx, me, capture, pos.itemName);
    } catch {
      showToast('Could not reach Cleanyfin on the server.', 'error');
    } finally {
      setButtonsBusy(false);
    }
  }

  async function handleToggleSpan() {
    if (state.busy) return;
    const ctx = getApi();
    if (!ctx) return;
    setButtonsBusy(true);
    try {
      const me = await ensureMe(ctx);
      if (!me || !me.mayMark || !me.serverRef || !me.user) {
        state.spanStart = null;
        unmountControls();
        return;
      }
      const pos = await resolveCurrentSession(ctx);
      if (pos.error) {
        showToast(pos.error, 'error');
        return;
      }
      if (!state.spanStart || state.spanStart.itemId !== pos.itemId) {
        const switched = Boolean(state.spanStart && state.spanStart.itemId !== pos.itemId);
        state.spanStart = {
          itemId: pos.itemId,
          atMs: pos.atMs,
          reportAgeMs: pos.reportAgeMs,
        };
        updateSpanUi();
        showToast(
          switched
            ? `Video changed — started scene at ${fmt(pos.atMs)} (Shift+S to stop)`
            : `Recording scene from ${fmt(pos.atMs)} (Shift+S to stop)`,
          'recording',
        );
        return;
      }
      const start = state.spanStart;
      if (pos.atMs < start.atMs) {
        showToast(`Current time (${fmt(pos.atMs)}) is before scene start (${fmt(start.atMs)}). Seek past start to stop.`, 'error');
        return;
      }
      state.spanStart = null;
      updateSpanUi();
      const capture = {
        captureVersion: 1,
        ref: newCaptureRef(pos.nowMs),
        capturedAt: new Date(pos.nowMs).toISOString(),
        author: toRef(me.user),
        surface: 'hotkey',
        target: {
          serverRef: toRef(me.serverRef),
          itemId: toRef(pos.itemId),
          mediaSourceId: toRef(pos.itemId),
        },
        clock: { kind: 'source' },
        kind: 'span',
        atMs: start.atMs,
        endAtMs: Math.max(start.atMs + 1, pos.atMs),
        window: {
          beforeMs: clampWindow(REACTION_MS + start.reportAgeMs),
          afterMs: clampWindow(AFTER_MS + pos.reportAgeMs),
        },
        observed: pos.observed,
      };
      await submitCapture(ctx, me, capture, pos.itemName);
    } catch {
      showToast('Could not reach Cleanyfin on the server.', 'error');
    } finally {
      setButtonsBusy(false);
    }
  }

  function buildControls() {
    const group = document.createElement('span');
    group.id = 'cleanyfinOsdGroup';
    group.className = 'cleanyfin-osd-group';

    const markBtn = document.createElement('button');
    markBtn.id = 'cleanyfinOsdMarkBtn';
    markBtn.type = 'button';
    markBtn.className = 'paper-icon-button-light autoSize cleanyfin-osd-btn';
    markBtn.title = 'Mark moment for Cleanyfin (Shift+M)';
    markBtn.setAttribute('aria-label', 'Mark moment for Cleanyfin');
    // Flag icon: universally reads as "drop a marker here" next to Play/Settings/Fullscreen.
    markBtn.appendChild(svgIcon(['M14.4 6L14 4H5v17h2v-7h5.6l.4 2h7V6h-5.6z']));
    markBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      void handleMarkMoment();
    });

    const spanBtn = document.createElement('button');
    spanBtn.id = 'cleanyfinOsdSpanBtn';
    spanBtn.type = 'button';
    spanBtn.className = 'paper-icon-button-light autoSize cleanyfin-osd-btn';
    spanBtn.title = 'Start scene span for Cleanyfin (Shift+S)';
    spanBtn.setAttribute('aria-label', 'Start scene span for Cleanyfin');
    spanBtn.setAttribute('aria-pressed', 'false');
    // Content-cut scissors icon: distinct from flag, clearly communicates start/stop scene trim.
    const dot = document.createElement('span');
    dot.className = 'cleanyfin-osd-dot';
    dot.setAttribute('aria-hidden', 'true');
    const icon = svgIcon([
      'M9.64 7.64c.23-.5.36-1.05.36-1.64 0-2.21-1.79-4-4-4S2 3.79 2 6s1.79 4 4 4c.59 0 1.14-.13 1.64-.36L10 12l-2.36 2.36C7.14 14.13 6.59 14 6 14c-2.21 0-4 1.79-4 4s1.79 4 4 4 4-1.79 4-4c0-.59-.13-1.14-.36-1.64L12 14l7 7h3v-1L9.64 7.64zM6 8c-1.1 0-2-.89-2-2s.9-2 2-2 2 .89 2 2-.9 2-2 2zm0 12c-1.1 0-2-.89-2-2s.9-2 2-2 2 .89 2 2-.9 2-2 2zm6-7.5c-.28 0-.5-.22-.5-.5s.22-.5.5-.5.5.22.5.5-.22.5-.5.5zM19 3l-6 6 2 2 7-7V3h-3z',
    ]);
    const badge = document.createElement('span');
    badge.className = 'cleanyfin-osd-badge';
    spanBtn.append(dot, icon, badge);
    spanBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      void handleToggleSpan();
    });

    group.append(markBtn, spanBtn);
    return group;
  }

  function ensureMutePill() {
    let pill = document.getElementById('cleanyfinMutePill');
    const host = getToastHost();
    if (!pill) {
      pill = document.createElement('div');
      pill.id = 'cleanyfinMutePill';
      pill.className = 'cleanyfin-mute-pill';
      pill.setAttribute('role', 'status');
      pill.setAttribute('aria-live', 'off');
      pill.dataset.visible = 'false';
      pill.textContent = 'Muted';
    }
    if (host && pill.parentElement !== host) host.appendChild(pill);
    return pill;
  }

  function setMutePillVisible(visible) {
    const existing = document.getElementById('cleanyfinMutePill');
    if (!visible) {
      if (existing) existing.dataset.visible = 'false';
      return;
    }
    const pill = ensureMutePill();
    pill.dataset.visible = 'true';
  }

  function applyVideoMuted(video, nextMuted) {
    if (!video || video.muted === nextMuted) return;
    muteState.expectedMuted = nextMuted;
    video.muted = nextMuted;
  }

  function stopMutePolling() {
    if (muteState.pollTimer) {
      window.clearInterval(muteState.pollTimer);
      muteState.pollTimer = 0;
    }
  }

  function updateMutePolling() {
    const v = muteState.video;
    const shouldPoll = Boolean(v && !v.paused && !v.ended && muteState.mutes.length > 0);
    if (shouldPoll && !muteState.pollTimer) {
      muteState.pollTimer = window.setInterval(evaluateLiveMute, 30);
    } else if (!shouldPoll && muteState.pollTimer) {
      stopMutePolling();
    }
  }

  function releaseAutoMute(video) {
    if (muteState.autoMuted && video) {
      muteState.autoMuted = false;
      applyVideoMuted(video, Boolean(muteState.userWantsMuted));
    } else {
      muteState.autoMuted = false;
    }
    setMutePillVisible(false);
  }

  function evaluateLiveMute() {
    const v = muteState.video;
    if (!v || muteState.mutes.length === 0 || v.ended) {
      releaseAutoMute(v);
      updateMutePolling();
      return;
    }
    const posMs = computePlaybackPositionMs(v, muteState.startOffsetMs, muteState.runtimeMs);
    const inSpan = !v.paused && isPositionInMuteSpan(muteState.mutes, posMs);
    if (inSpan) {
      if (!muteState.autoMuted) {
        muteState.autoMuted = true;
      }
      if (!v.muted) {
        applyVideoMuted(v, true);
      }
      setMutePillVisible(true);
    } else if (muteState.autoMuted) {
      releaseAutoMute(v);
    }
  }

  function detachMuteVideo() {
    window.clearTimeout(muteState.retryTimer);
    muteState.retryTimer = 0;
    stopMutePolling();
    const v = muteState.video;
    if (v && muteState.listeners) {
      for (const [evt, fn] of Object.entries(muteState.listeners)) {
        v.removeEventListener(evt, fn);
      }
    }
    releaseAutoMute(v);
    muteState.video = null;
    muteState.videoSrc = '';
    muteState.itemId = '';
    muteState.resolvedFromSession = false;
    muteState.lastSessionCheckAt = 0;
    muteState.startOffsetMs = 0;
    muteState.runtimeMs = 0;
    muteState.mutes = [];
    muteState.listeners = null;
    muteState.expectedMuted = null;
    muteState.loadSeq += 1;
  }

  async function resolveDeviceSessionForMute(ctx) {
    if (!ctx.deviceId) return null;
    const res = await apiFetch(ctx, `Sessions?DeviceId=${encodeURIComponent(ctx.deviceId)}`);
    if (res.status !== 200 || !Array.isArray(res.body)) return null;
    // Match strictly on this browser's own DeviceId (never adopt another device such as a TV) and skip STALE_MS
    // so resuming after a long pause still resolves the item cleanly.
    const active = res.body.find(
      (s) => s && s.NowPlayingItem && s.DeviceId === ctx.deviceId && String(s.UserId || '').replace(/-/g, '') === ctx.userId,
    );
    if (!active) return null;
    const itemId = String(active.NowPlayingItem.Id || '').replace(/-/g, '').toLowerCase();
    if (!itemId) return null;
    const runtimeTicks = active.NowPlayingItem.RunTimeTicks;
    const runtimeMs = typeof runtimeTicks === 'number' && runtimeTicks > 0 ? Math.round(runtimeTicks / TICKS_PER_MS) : 0;
    const sessionPositionMs = Math.max(0, Math.round((active.PlayState?.PositionTicks ?? 0) / TICKS_PER_MS));
    return { itemId, runtimeMs, sessionPositionMs };
  }

  async function fetchMutesForVideo(ctx, video, seq, attempt = 0) {
    if (muteState.loadSeq !== seq || muteState.video !== video) return;

    const currentSrc = video.currentSrc || video.src || '';
    if (!currentSrc) return;

    const parsed = parseVideoMediaInfo(currentSrc);
    let itemId = parsed.itemId;
    let startOffsetMs = parsed.startOffsetMs;
    let runtimeMs = muteState.runtimeMs;
    let resolvedFromSession = !itemId;

    try {
      if (!itemId || startOffsetMs > 0) {
        muteState.lastSessionCheckAt = Date.now();
        const sess = await resolveDeviceSessionForMute(ctx);
        if (muteState.loadSeq !== seq || muteState.video !== video) return;
        if (sess) {
          if (!itemId) {
            itemId = sess.itemId;
            // Detect zero-based transcoded HLS/blob timeline offset if the server reports a much later position.
            if (sess.sessionPositionMs > 10_000 && Number.isFinite(video.currentTime) && video.currentTime < 15) {
              const shortDuration = !Number.isFinite(video.duration)
                || (sess.runtimeMs > 0 && video.duration * 1000 < sess.runtimeMs - 2000);
              if (shortDuration) {
                startOffsetMs = Math.max(0, Math.round(sess.sessionPositionMs - video.currentTime * 1000));
              }
            }
          }
          if (sess.runtimeMs) runtimeMs = sess.runtimeMs;
        } else if ((!itemId || (startOffsetMs > 0 && !runtimeMs)) && attempt < 3) {
          const delay = attempt === 0 ? 750 : attempt === 1 ? 1500 : 3000;
          muteState.retryTimer = window.setTimeout(() => {
            void fetchMutesForVideo(ctx, video, seq, attempt + 1);
          }, delay);
          if (!itemId) return;
        }
      }

      if (!itemId) return;
      const itemChanged = itemId !== muteState.itemId;
      muteState.itemId = itemId;
      muteState.resolvedFromSession = resolvedFromSession;
      muteState.startOffsetMs = startOffsetMs;
      if (runtimeMs) muteState.runtimeMs = runtimeMs;

      if (!itemChanged && muteState.mutes.length > 0) {
        evaluateLiveMute();
        updateMutePolling();
        return;
      }

      const res = await apiFetch(ctx, `Cleanyfin/marking/items/${encodeURIComponent(itemId)}/mutes`);
      if (muteState.loadSeq !== seq || muteState.video !== video) return;
      if (res.status === 200 && res.body) {
        muteState.mutes = normalizeMuteSpans(res.body.mutes);
        evaluateLiveMute();
        updateMutePolling();
      }
    } catch {
      if (muteState.loadSeq === seq && muteState.video === video && attempt < 2) {
        muteState.retryTimer = window.setTimeout(() => {
          void fetchMutesForVideo(ctx, video, seq, attempt + 1);
        }, attempt === 0 ? 1000 : 2500);
      }
    }
  }

  function findActiveVideoElement() {
    const osdPage = getActiveOsdPage();
    if (osdPage) {
      const inOsd = osdPage.querySelector('video');
      if (inOsd) return inOsd;
    }
    return document.querySelector('video.htmlvideoplayer');
  }

  function syncLiveMuting(ctx) {
    const video = findActiveVideoElement();
    if (!video || !ctx) {
      if (muteState.video) detachMuteVideo();
      return;
    }

    const src = video.currentSrc || video.src || '';
    const authKey = `${ctx.userId}:${ctx.token}`;
    if (muteState.video === video && muteState.videoSrc === src && muteState.authKey === authKey) {
      updateMutePolling();
      return;
    }

    detachMuteVideo();
    muteState.video = video;
    muteState.videoSrc = src;
    muteState.authKey = authKey;
    muteState.userWantsMuted = Boolean(video.muted);
    muteState.autoMuted = false;
    muteState.expectedMuted = null;

    const seq = muteState.loadSeq;
    const onVolumeChange = () => {
      if (muteState.video !== video) return;
      if (muteState.expectedMuted !== null && video.muted === muteState.expectedMuted) {
        muteState.expectedMuted = null;
        return;
      }
      muteState.expectedMuted = null;
      if (!muteState.autoMuted) {
        muteState.userWantsMuted = Boolean(video.muted);
      } else if (!video.muted) {
        muteState.userWantsMuted = false;
        evaluateLiveMute();
      }
    };
    const onMediaTick = (evt) => {
      if (muteState.video !== video) return;
      const latestSrc = video.currentSrc || video.src || '';
      if (latestSrc && latestSrc !== muteState.videoSrc) {
        syncLiveMuting(getApi());
        return;
      }
      if (evt && evt.type === 'playing' && latestSrc) {
        const needsSessionRefresh = muteState.resolvedFromSession
          || !muteState.itemId
          || (muteState.startOffsetMs > 0 && !muteState.runtimeMs);
        if (needsSessionRefresh && Date.now() - muteState.lastSessionCheckAt >= 1500) {
          const currentCtx = getApi();
          if (currentCtx) void fetchMutesForVideo(currentCtx, video, muteState.loadSeq, 0);
        }
      }
      evaluateLiveMute();
      updateMutePolling();
    };
    const onPauseOrEnd = () => {
      if (muteState.video !== video) return;
      releaseAutoMute(video);
      updateMutePolling();
    };

    muteState.listeners = {
      play: onMediaTick,
      playing: onMediaTick,
      seeking: onMediaTick,
      seeked: onMediaTick,
      loadedmetadata: onMediaTick,
      pause: onPauseOrEnd,
      ended: onPauseOrEnd,
      emptied: onPauseOrEnd,
      volumechange: onVolumeChange,
    };
    for (const [evt, fn] of Object.entries(muteState.listeners)) {
      video.addEventListener(evt, fn);
    }

    if (src) {
      void fetchMutesForVideo(ctx, video, seq, 0);
    }
  }

  function unmountControls() {
    const existing = document.getElementById('cleanyfinOsdGroup');
    if (existing) existing.remove();
  }

  async function syncOsd() {
    state.syncQueued = false;
    const ctx = getApi();
    syncLiveMuting(ctx);

    const osdPage = getActiveOsdPage();
    if (!osdPage) {
      if (state.spanStart) {
        state.spanStart = null;
      }
      return;
    }

    const buttonsRow = osdPage.querySelector('.videoOsdBottom .buttons');
    if (!buttonsRow) return;

    if (!ctx) {
      unmountControls();
      return;
    }

    const authKey = `${ctx.userId}:${ctx.token}`;
    if (state.authKey === authKey && state.me?.mayMark && buttonsRow.querySelector('#cleanyfinOsdGroup')) {
      return;
    }

    const me = await ensureMe(ctx);
    if (!me || !me.mayMark) {
      unmountControls();
      return;
    }

    if (!getActiveOsdPage()) return;
    let group = buttonsRow.querySelector('#cleanyfinOsdGroup');
    if (!group) {
      group = buildControls();
      const anchor = buttonsRow.querySelector('.btnVideoOsdSettings')
        || buttonsRow.querySelector('.btnFullscreen');
      if (anchor && anchor.parentElement === buttonsRow) {
        buttonsRow.insertBefore(group, anchor);
      } else {
        buttonsRow.appendChild(group);
      }
    }
    updateSpanUi();
  }

  function scheduleSync() {
    if (state.syncQueued) return;
    state.syncQueued = true;
    window.requestAnimationFrame(() => void syncOsd());
  }

  function isEditableTarget(target) {
    if (!target || !(target instanceof Element)) return false;
    const tag = target.tagName;
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;
    return target.isContentEditable;
  }

  window.addEventListener('keydown', (e) => {
    if (e.repeat || e.ctrlKey || e.metaKey || e.altKey || !e.shiftKey) return;
    const key = String(e.key || '').toLowerCase();
    if (key !== 'm' && key !== 's') return;
    if (isEditableTarget(e.target)) return;
    if (!getActiveOsdPage()) return;
    if (!state.me || !state.me.mayMark) return;

    e.preventDefault();
    e.stopPropagation();
    if (key === 'm') {
      void handleMarkMoment();
    } else if (key === 's') {
      void handleToggleSpan();
    }
  }, true);

  document.addEventListener('fullscreenchange', () => {
    const host = getToastHost();
    for (const id of ['cleanyfinOsdToast', 'cleanyfinMutePill']) {
      const el = document.getElementById(id);
      if (el && host && el.parentElement !== host) host.appendChild(el);
    }
  });

  const observer = new MutationObserver(scheduleSync);
  if (document.body) {
    observer.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
  }
  window.addEventListener('hashchange', scheduleSync);
  document.addEventListener('viewshow', scheduleSync);
  scheduleSync();
})();
