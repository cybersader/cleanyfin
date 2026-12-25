import { $, fmt, jf, loginForm, marking, session, signOut } from './common.js';
import {
  QUICK_CATEGORIES, dequeue, estimate, exportJson, markRefused, newCaptureRef, outbox, pointCapture, queueCapture, spanCapture,
} from './capture-core.js';

const TICKS_PER_MS = 10000; // Jellyfin ticks are 100 ns
const STALE_MS = 60_000; // after this long without a session report, stop offering Mark

const state = {
  report: null, reportSeenAt: 0, spanStart: null, spanCategory: undefined, serverRef: null, sending: false, timer: undefined,
  // Household admins may mark any playing session (a parent's phone, a child's TV); everyone else only their own.
  admin: false, sessionId: null, pickKey: '',
};
const captureNow = $('captureNow');
const nowBlock = $('nowBlock');
const offlineBadge = $('offlineBadge');
const captureStatus = $('captureStatus');
const markBtn = $('markBtn');
const spanBtn = $('spanBtn');
const catBtns = Array.from(document.querySelectorAll('button.cat'));
const label = (c) => QUICK_CATEGORIES.find((q) => q.id === c)?.label ?? 'no category';
const recent = [];

function setEnabled(enabled) {
  for (const b of [markBtn, spanBtn, ...catBtns]) b.disabled = !enabled;
}

/** Where the page stands: live (a fresh report), idle (nothing playing) or offline (cannot reach the server). */
function setNow(text, nowState) {
  captureNow.textContent = text;
  nowBlock.dataset.state = nowState;
  offlineBadge.hidden = nowState !== 'offline';
}

/** Start scene, or Stop scene while one is open (pressed, with a live recording dot). */
function setSpanOpen(open, startMs = null) {
  const title = spanBtn.querySelector('.action-title');
  const sub = spanBtn.querySelector('.action-sub');
  if (title && sub) {
    title.textContent = open ? 'Stop scene' : 'Start scene';
    sub.textContent = open
      ? (startMs !== null ? `Recording from ${fmt(startMs)} — tap to end` : 'Recording — tap to end')
      : 'Tap at start, tap again to stop';
  } else {
    spanBtn.textContent = open ? 'Stop scene' : 'Start scene';
  }
  spanBtn.classList.toggle('open', open);
  spanBtn.setAttribute('aria-pressed', String(open));
}

const piece = (tag, cls, text) => {
  const el = document.createElement(tag);
  el.className = cls;
  el.textContent = text;
  return el;
};

function renderRecent() {
  // One row per press: when, what, and whether the server has it.
  $('captureList').replaceChildren(...recent.slice(-5).reverse().map(({ c, sent }) => {
    const li = document.createElement('li');
    const when = c.kind === 'span' ? `${fmt(c.atMs)}–${fmt(c.endAtMs ?? c.atMs)}` : `≈${fmt(c.atMs)}`;
    const state = piece('span', 'sent', sent);
    state.dataset.state = sent === 'sent' ? 'sent' : sent.startsWith('refused') ? 'refused' : 'waiting';
    li.append(piece('time', 'mono', when), ' ', piece('span', 'cat-name', label(c.category)), ' ', state);
    return li;
  }));
}

async function renderQueue() {
  const items = await outbox();
  const refused = items.filter((i) => i.refusal);
  $('queueCount').textContent = String(items.length);
  $('exportBtn').hidden = items.length === 0;
  $('queueStatus').textContent = items.length === 0 ? '' :
    `${items.length - refused.length} waiting to send` + (refused.length ? `, ${refused.length} refused by the server (${refused[0].refusal})` : '') + '.';
  document.body.dataset.queued = String(items.length);
}

/** Sends everything in the outbox, oldest first. A capture leaves the outbox only when the server has it. */
async function flush() {
  if (state.sending) return;
  state.sending = true;
  try {
    for (const item of await outbox()) {
      if (item.refusal) continue;
      let res;
      try {
        res = await marking('captures', { method: 'POST', body: item.capture });
      } catch {
        break; // offline: keep everything queued and try again later
      }
      if (res.status === 201 || res.status === 200) {
        await dequeue(item.capture.ref);
        const r = recent.find((x) => x.c.ref === item.capture.ref);
        if (r) r.sent = 'sent';
      } else if (res.status >= 400 && res.status < 500 && res.status !== 401 && res.status !== 408 && res.status !== 429) {
        await markRefused(item.capture.ref, res.refusal ?? `HTTP ${res.status}`);
        const r = recent.find((x) => x.c.ref === item.capture.ref);
        if (r) r.sent = `refused: ${res.refusal ?? res.status}`;
      } else {
        break;
      }
    }
  } finally {
    state.sending = false;
    renderRecent();
    await renderQueue();
  }
}

async function record(capture) {
  try {
    await queueCapture(capture);
    recent.push({ c: capture, sent: 'waiting' });
    captureStatus.textContent = `Saved ${capture.kind === 'span' ? 'span' : 'moment'} at ${fmt(capture.atMs)} (${label(capture.category)}).`;
    renderRecent();
    await flush();
  } catch (err) {
    captureStatus.textContent = `Not saved: ${err.message}`;
  }
}

// ---------------- add to home screen ----------------

/** Offers to install this page as a phone app; stays out of the way once installed or dismissed. */
function setupInstall() {
  const banner = $('install');
  const installBtn = $('installBtn');
  const DISMISSED = 'cleanyfin.install.dismissed';
  const standalone = () => window.matchMedia?.('(display-mode: standalone)').matches || window.navigator.standalone === true;
  const dismissed = () => { try { return localStorage.getItem(DISMISSED) === '1'; } catch { return false; } };
  let deferred = null;
  const render = () => { banner.hidden = standalone() || dismissed(); };
  window.addEventListener('beforeinstallprompt', (e) => {
    e.preventDefault();
    deferred = e;
    $('installTip').textContent = 'Install Cleanyfin on this phone for 1-tap marking.';
    installBtn.hidden = false;
    render();
  });
  installBtn.addEventListener('click', async () => {
    if (!deferred) return;
    const prompt = deferred;
    deferred = null;
    await prompt.prompt();
    const choice = await prompt.userChoice.catch(() => null);
    if (choice?.outcome === 'accepted') banner.hidden = true;
  });
  $('installClose').addEventListener('click', () => {
    try { localStorage.setItem(DISMISSED, '1'); } catch { /* private mode: hide for this visit only */ }
    banner.hidden = true;
  });
  window.addEventListener('appinstalled', () => { banner.hidden = true; });
  window.matchMedia?.('(display-mode: standalone)').addEventListener?.('change', render);
  render();
}
setupInstall();

const live = () => state.report && Date.now() - state.reportSeenAt < STALE_MS;

markBtn.addEventListener('click', () => {
  if (!live()) return;
  const now = Date.now();
  void record(pointCapture(state.report, now, newCaptureRef(now)));
});

for (const b of catBtns) {
  b.addEventListener('click', () => {
    if (!live()) return;
    const category = b.dataset.cat;
    if (state.spanStart) {
      // While a span is open, a category names the span instead of saving a separate moment.
      state.spanCategory = category;
      captureStatus.textContent = `Scene started at ${fmt(state.spanStart.atMs)}, tagged ${label(category)}. Tap Stop scene when it ends.`;
      return;
    }
    const now = Date.now();
    void record(pointCapture(state.report, now, newCaptureRef(now), category));
  });
}

spanBtn.addEventListener('click', () => {
  if (!live()) return;
  const now = Date.now();
  if (!state.spanStart) {
    state.spanStart = estimate(state.report, now);
    state.spanCategory = undefined;
    setSpanOpen(true, state.spanStart.atMs);
    captureStatus.textContent = `Scene started at ${fmt(state.spanStart.atMs)}. Tap a category if you want, then Stop scene.`;
    return;
  }
  const capture = spanCapture(state.spanStart, state.report, now, newCaptureRef(now), state.spanCategory);
  state.spanStart = null;
  state.spanCategory = undefined;
  setSpanOpen(false);
  void record(capture);
});

$('exportBtn').addEventListener('click', async () => {
  const items = await outbox();
  const blob = new Blob([exportJson(items.map((i) => i.capture))], { type: 'application/json' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `cleanyfin-captures-${new Date().toISOString().slice(0, 10)}.json`;
  a.click();
  URL.revokeObjectURL(a.href);
});

$('signOutBtn').addEventListener('click', async () => {
  window.clearInterval(state.timer);
  await signOut();
  location.reload();
});

const tvName = (s, own) => `${s.DeviceName ?? s.Client ?? 'TV'}${own(s) ? '' : ` (${s.UserName ?? 'another account'})`}`;

/**
 * With two or more playing sessions the person chooses which TV they are watching; the choice sticks while that
 * session stays active. With one, it is used. Returns the chosen session or null.
 */
function pickSession(playing, own) {
  const label = $('sessionPickLabel');
  const pick = $('sessionPick');
  if (playing.length < 2) {
    label.hidden = true;
    state.pickKey = '';
    state.sessionId = playing[0]?.Id ?? null;
    return playing[0] ?? null;
  }
  if (!playing.some((s) => s.Id === state.sessionId)) {
    // Default to this person's own most recent TV, else the most recent one; the picker shows which.
    state.sessionId = (playing.find(own) ?? playing[0]).Id;
  }
  const options = playing.map((s) => [s.Id, `${tvName(s, own)}: ${s.NowPlayingItem.Name}`]);
  const key = JSON.stringify(options);
  if (key !== state.pickKey) {
    // Rebuild only when the sessions change, so an open picker is not reset by the next poll.
    state.pickKey = key;
    pick.replaceChildren(...options.map(([id, text]) => new Option(text, id)));
  }
  pick.value = state.sessionId;
  label.hidden = false;
  return playing.find((s) => s.Id === state.sessionId) ?? null;
}

$('sessionPick').addEventListener('change', (e) => {
  if (e.target.value === state.sessionId) return;
  state.sessionId = e.target.value;
  // A span belongs to one playback; switching TVs abandons an open one.
  if (state.spanStart) {
    state.spanStart = null;
    state.spanCategory = undefined;
    setSpanOpen(false);
    captureStatus.textContent = 'Switched TV. The open span was dropped.';
  }
  void poll();
});

async function poll() {
  const me = session();
  if (!me) return;
  try {
    if (!state.serverRef) {
      const info = await jf('/System/Info/Public');
      state.serverRef = info.body?.Id ?? null;
    }
    const res = await jf('/Sessions?activeWithinSeconds=960');
    if (res.status !== 200 || !Array.isArray(res.body)) throw new Error(`HTTP ${res.status}`);
    // This person's own playback (or, for a household admin, any playback), and never this page's own session.
    const own = (s) => (s.UserId ?? '').replace(/-/g, '') === me.userId;
    const playing = res.body.filter((s) => s.NowPlayingItem && (state.admin || own(s)))
      .sort((a, b) => Date.parse(b.LastPlaybackCheckIn ?? 0) - Date.parse(a.LastPlaybackCheckIn ?? 0));
    const active = pickSession(playing, own);
    if (!active || !state.serverRef) {
      state.report = null;
      setNow(state.admin
        ? 'Nothing is playing in the household. Start a movie on the TV.'
        : 'Nothing is playing on your account. Start a movie on the TV.', 'idle');
      setEnabled(false);
      return;
    }
    const polledAt = Date.now();
    const checkIn = active.LastPlaybackCheckIn ? Date.parse(active.LastPlaybackCheckIn) : NaN;
    const itemId = active.NowPlayingItem.Id.replace(/-/g, '');
    state.report = {
      serverRef: state.serverRef,
      userId: me.userId,
      itemId,
      mediaSourceId: (active.PlayState?.MediaSourceId ?? itemId).replace(/-/g, ''),
      positionMs: Math.round((active.PlayState?.PositionTicks ?? 0) / TICKS_PER_MS),
      polledAtMs: polledAt,
      // How long ago the TV app last confirmed its position: only widens the search window.
      reportedAtMs: Number.isFinite(checkIn) && checkIn <= polledAt ? checkIn : polledAt,
      paused: active.PlayState?.IsPaused ?? false,
    };
    state.reportSeenAt = polledAt;
    setNow(`${active.NowPlayingItem.Name}, ${fmt(estimate(state.report, polledAt).atMs)}` +
      `${state.report.paused ? ', paused' : ''}, on ${tvName(active, own)}`, 'live');
    setEnabled(true);
    document.body.dataset.playing = itemId;
  } catch {
    // Offline or the server is restarting: keep the last report for a while so a press still lands in the outbox.
    if (!live()) setEnabled(false);
    // The last known title stays; the Offline badge says the server cannot be reached right now.
    setNow(state.report ? captureNow.textContent : 'Cannot reach the server.', 'offline');
  }
  await flush();
}

window.addEventListener('online', () => void flush());

let activeHandoff = null;
let handoffGen = 0;
async function checkHandoff() {
  if (!session()) return;
  const gen = handoffGen;
  try {
    const res = await marking('handoff');
    if (gen !== handoffGen) return;
    if (res.status !== 200 || !res.body?.active) {
      activeHandoff = null;
      $('handoffBanner').hidden = true;
      return;
    }
    activeHandoff = res.body;
    const title = res.body.itemName ?? 'this title';
    $('handoffText').textContent = `Edit "${title}" at ${fmt(res.body.atMs)}?`;
    const who = session()?.name ? `marked as ${session().name}` : 'marked on TV';
    const from = res.body.deviceName ? ` from ${res.body.deviceName}` : '';
    $('handoffSub').textContent = `TV handoff (${who}${from}). Your mark is saved even if you dismiss.`;
    $('handoffBanner').hidden = false;
  } catch { /* offline or restarting: leave banner untouched */ }
}

$('handoffOpen').addEventListener('click', async () => {
  const h = activeHandoff;
  if (!h) return;
  handoffGen++;
  $('handoffBanner').hidden = true;
  activeHandoff = null;
  await marking('handoff', { method: 'DELETE' }).catch(() => null);
  const qs = new URLSearchParams({ item: h.itemId, at: String(Math.max(0, Math.round(h.atMs ?? 0))) });
  if (h.captureRef) qs.set('capture', h.captureRef);
  location.href = `review?${qs.toString()}`;
});

$('handoffDismiss').addEventListener('click', async () => {
  handoffGen++;
  $('handoffBanner').hidden = true;
  activeHandoff = null;
  await marking('handoff', { method: 'DELETE' }).catch(() => null);
});

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'visible') void checkHandoff();
});

loginForm('Phone', async (s) => {
  $('whoami').textContent = `(${s.name})`;
  const me = await marking('me').catch(() => null);
  state.admin = Boolean(me?.status === 200 && me.body?.roles?.includes('admin'));
  void renderQueue();
  void poll();
  void checkHandoff();
  state.timer = window.setInterval(() => void poll(), 1000);
  window.setInterval(() => void checkHandoff(), 15_000);
});
