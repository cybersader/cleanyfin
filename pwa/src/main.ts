import './style.css';
import {
  QUICK_CATEGORIES, allCaptures, estimate, exportJson, newCaptureRef, pointCapture, saveCapture, spanCapture,
  type CaptureV1, type Estimate, type QuickCategory, type SessionReport,
} from './capture';
import { normId, playingFor, selectSession, sessionLabel, type JfSession } from './sessions';
import { loadOrCreateKey, newKey, newNonce, type HubKey, type SeedStore } from './signing';
import { prepareSubmission } from './submit';

const $ = <T extends HTMLElement>(id: string): T => {
  const el = document.getElementById(id);
  if (!el) throw new Error(`missing #${id}`);
  return el as T;
};

const jfBaseEl = $<HTMLInputElement>('jfBase');
const jfTokenEl = $<HTMLInputElement>('jfToken');
const apiBaseEl = $<HTMLInputElement>('apiBase');
const keyIdEl = $<HTMLInputElement>('keyId');
const keyStatusEl = $<HTMLParagraphElement>('keyStatus');
const statusEl = $<HTMLParagraphElement>('status');
const nowPlayingEl = $<HTMLParagraphElement>('nowPlaying');
const positionEl = $<HTMLSpanElement>('position');
const inMsEl = $<HTMLSpanElement>('inMs');
const outMsEl = $<HTMLSpanElement>('outMs');
const resultEl = $<HTMLPreElement>('result');
const categoryEl = $<HTMLSelectElement>('category');
const severityEl = $<HTMLSelectElement>('severity');
const actionEl = $<HTMLSelectElement>('action');
const sessionPickEl = $<HTMLSelectElement>('sessionPick');
const sessionPickRowEl = $<HTMLLabelElement>('sessionPickRow');

const TICKS_PER_MS = 10000; // Jellyfin ticks are 100ns; 10000 ticks = 1 ms

interface NowPlaying {
  id: string;
  name: string;
  runtimeMs: number;
}

const state: {
  timer: number | undefined;
  item: NowPlaying | null;
  fp: string | null;
  posMs: number;
  inMs: number | null;
  outMs: number | null;
  report: SessionReport | null;
  spanStart: Estimate | null;
  spanCategory: QuickCategory | undefined;
  /** The signed-in user (GET /Users/Me); only their sessions are considered. */
  meId: string | null;
  /** The session the person picked when several are playing. */
  chosenSessionId: string | null;
} = {
  timer: undefined, item: null, fp: null, posMs: 0, inMs: null, outMs: null,
  report: null, spanStart: null, spanCategory: undefined, meId: null, chosenSessionId: null,
};

// ---- Mark while watching (capture-v1, stored on this phone) ----

const serverRefEl = $<HTMLInputElement>('serverRef');
const captureNowEl = $<HTMLParagraphElement>('captureNow');
const captureStatusEl = $<HTMLParagraphElement>('captureStatus');
const captureListEl = $<HTMLOListElement>('captureList');
const captureCountEl = $<HTMLSpanElement>('captureCount');
const markBtn = $<HTMLButtonElement>('markBtn');
const spanBtn = $<HTMLButtonElement>('spanBtn');
const catBtns = Array.from(document.querySelectorAll<HTMLButtonElement>('button.cat'));

const fmt = (ms: number): string => {
  const s = Math.floor(ms / 1000);
  const hh = Math.floor(s / 3600);
  const mm = String(Math.floor((s % 3600) / 60)).padStart(2, '0');
  const ss = String(s % 60).padStart(2, '0');
  return hh > 0 ? `${hh}:${mm}:${ss}` : `${mm}:${ss}`;
};
const label = (c?: QuickCategory): string => QUICK_CATEGORIES.find((q) => q.id === c)?.label ?? 'no category';

function setCaptureEnabled(enabled: boolean): void {
  for (const b of [markBtn, spanBtn, ...catBtns]) b.disabled = !enabled;
}

async function refreshCaptures(): Promise<void> {
  const captures = await allCaptures();
  captureCountEl.textContent = String(captures.length);
  captureListEl.replaceChildren(
    ...captures.slice(-5).reverse().map((c) => {
      const li = document.createElement('li');
      const when = c.kind === 'span' ? `${fmt(c.atMs)}–${fmt(c.endAtMs ?? c.atMs)}` : `≈${fmt(c.atMs)}`;
      li.textContent = `${when} · ${label(c.category)} · look within ${Math.round((c.window.beforeMs + c.window.afterMs) / 1000)} s`;
      return li;
    }),
  );
}

async function record(capture: CaptureV1): Promise<void> {
  try {
    await saveCapture(capture);
    captureStatusEl.textContent = `Saved ${capture.kind === 'span' ? 'span' : 'moment'} at ${fmt(capture.atMs)} (${label(capture.category)}).`;
    await refreshCaptures();
  } catch (err) {
    captureStatusEl.textContent = `Not saved: ${(err as Error).message}`;
  }
}

markBtn.addEventListener('click', () => {
  if (!state.report) return;
  const now = Date.now();
  void record(pointCapture(state.report, now, newCaptureRef(now)));
});

for (const b of catBtns) {
  b.addEventListener('click', () => {
    if (!state.report) return;
    const category = b.dataset.cat as QuickCategory;
    if (state.spanStart) {
      // While a span is open, a category names the span instead of saving a separate moment.
      state.spanCategory = category;
      captureStatusEl.textContent = `Span started at ${fmt(state.spanStart.atMs)} · ${label(category)}. Tap End when it is over.`;
      return;
    }
    const now = Date.now();
    void record(pointCapture(state.report, now, newCaptureRef(now), category));
  });
}

spanBtn.addEventListener('click', () => {
  if (!state.report) return;
  const now = Date.now();
  if (!state.spanStart) {
    state.spanStart = estimate(state.report, now);
    state.spanCategory = undefined;
    spanBtn.textContent = 'End';
    spanBtn.classList.add('open');
    captureStatusEl.textContent = `Span started at ${fmt(state.spanStart.atMs)}. Tap a category if you like, then End.`;
    return;
  }
  const capture = spanCapture(state.spanStart, state.report, now, newCaptureRef(now), state.spanCategory);
  state.spanStart = null;
  state.spanCategory = undefined;
  spanBtn.textContent = 'Start';
  spanBtn.classList.remove('open');
  void record(capture);
});

$<HTMLButtonElement>('exportBtn').addEventListener('click', async () => {
  const captures = await allCaptures();
  const blob = new Blob([exportJson(captures)], { type: 'application/json' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `cleanyfin-captures-${new Date().toISOString().slice(0, 10)}.json`;
  a.click();
  URL.revokeObjectURL(a.href);
});

void refreshCaptures();

function setStatus(msg: string, ok = true): void {
  statusEl.textContent = msg;
  statusEl.style.color = ok ? '#8fce9b' : '#f08a8a';
}

// ---- This browser's hub signing key (cleanyfin-request-v1) ----

/** localStorage, or a memory-only store when the browser refuses it (the key then lasts for this page only). */
function seedStore(): { store: SeedStore; persistent: boolean } {
  try {
    const probe = '__cleanyfin_probe__';
    localStorage.setItem(probe, '1');
    localStorage.removeItem(probe);
    return { store: localStorage, persistent: true };
  } catch {
    const memory = new Map<string, string>();
    return { store: { getItem: (k) => memory.get(k) ?? null, setItem: (k, v) => void memory.set(k, v) }, persistent: false };
  }
}

const seeds = seedStore();
let hubKey: HubKey = loadOrCreateKey(seeds.store);

function showKey(note = ''): void {
  keyIdEl.value = hubKey.keyId;
  keyStatusEl.textContent = note || (seeds.persistent ? '' : 'This browser will not keep the key: it lasts until the page closes.');
}
showKey();

$<HTMLButtonElement>('copyKeyBtn').addEventListener('click', async () => {
  try {
    // navigator.clipboard needs a secure context; on a plain-http LAN address fall back to the selection.
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(hubKey.keyId);
    } else {
      keyIdEl.select();
      if (!document.execCommand('copy')) throw new Error('copy refused');
    }
    showKey('Copied.');
  } catch {
    keyIdEl.select();
    showKey('Selected: copy it with your keyboard or the share menu.');
  }
});

$<HTMLButtonElement>('newKeyBtn').addEventListener('click', () => {
  if (!window.confirm('Start a new signing key? Your current key id, and any trust a moderator gave it, will no longer be used from this browser.')) return;
  hubKey = newKey(seeds.store);
  showKey('New key created.');
});

function clearPlaying(nowPlaying: string, capture: string): void {
  nowPlayingEl.textContent = nowPlaying;
  captureNowEl.textContent = capture;
  state.item = null;
  state.report = null;
  setCaptureEnabled(false);
}

function showSessionChoice(options: JfSession[]): void {
  const current = Array.from(sessionPickEl.options).map((o) => o.value).join('|');
  const next = options.map((s) => s.Id ?? '').join('|');
  if (current !== `|${next}`) {
    const prompt = document.createElement('option');
    prompt.value = '';
    prompt.textContent = 'Choose the TV you are watching…';
    sessionPickEl.replaceChildren(prompt, ...options.map((s) => {
      const o = document.createElement('option');
      o.value = s.Id ?? '';
      o.textContent = sessionLabel(s);
      return o;
    }));
  }
  sessionPickRowEl.hidden = false;
}

sessionPickEl.addEventListener('change', () => {
  state.chosenSessionId = sessionPickEl.value || null;
  void poll();
});

/** Who the token belongs to. An API key has no user, so marks could not be tied to anyone's playback. */
async function whoAmI(jf: string): Promise<string | null> {
  const res = await fetch(`${jf}/Users/Me`, { headers: { 'X-Emby-Token': jfTokenEl.value } });
  if (!res.ok) return null;
  const me = (await res.json()) as { Id?: string };
  return normId(me.Id) || null;
}

async function poll(): Promise<void> {
  const jf = jfBaseEl.value.replace(/\/+$/, '');
  try {
    if (!state.meId) {
      state.meId = await whoAmI(jf);
      if (!state.meId) {
        setStatus('Jellyfin /Users/Me failed: sign in with your own user access token, not an API key', false);
        return;
      }
    }
    const res = await fetch(`${jf}/Sessions`, { headers: { 'X-Emby-Token': jfTokenEl.value } });
    if (!res.ok) {
      setStatus(`Jellyfin /Sessions -> HTTP ${res.status}`, false);
      return;
    }
    const sessions = (await res.json()) as JfSession[];
    const selection = selectSession(sessions, state.meId, state.chosenSessionId);
    if (selection.kind === 'none') {
      sessionPickRowEl.hidden = true;
      clearPlaying('— nothing playing on your account —', 'Nothing is playing on your account. Start a movie on the TV.');
      return;
    }
    if (selection.kind === 'choose') {
      // Several of this person's sessions are playing: never guess which one the marks belong to.
      showSessionChoice(selection.options);
      clearPlaying('— several sessions are playing: choose one —', 'Several TVs are playing. Choose the one you are watching.');
      setStatus('connected: choose a session');
      return;
    }
    const active = selection.session;
    if (!active.NowPlayingItem) return;
    // Keep the picker visible while several are playing, so the person can switch TVs.
    const playing = playingFor(sessions, state.meId);
    if (playing.length > 1) {
      showSessionChoice(playing);
      sessionPickEl.value = active.Id ?? '';
    } else {
      sessionPickRowEl.hidden = true;
    }
    const polledAt = Date.now();
    const checkIn = active.LastPlaybackCheckIn ? Date.parse(active.LastPlaybackCheckIn) : NaN;
    state.report = {
      serverRef: serverRefEl.value || 'home',
      userId: state.meId,
      itemId: active.NowPlayingItem.Id,
      mediaSourceId: active.PlayState?.MediaSourceId ?? active.NowPlayingItem.Id,
      positionMs: Math.round((active.PlayState?.PositionTicks ?? 0) / TICKS_PER_MS),
      polledAtMs: polledAt,
      // How long ago the TV app last confirmed its position: only widens the search window.
      reportedAtMs: Number.isFinite(checkIn) && checkIn <= polledAt ? checkIn : polledAt,
      paused: active.PlayState?.IsPaused ?? false,
    };
    captureNowEl.textContent = `${active.NowPlayingItem.Name} · ${fmt(state.report.positionMs)}${state.report.paused ? ' · paused' : ''}`;
    setCaptureEnabled(true);
    const npi = active.NowPlayingItem;
    state.item = {
      id: npi.Id,
      name: npi.Name,
      runtimeMs: Math.round((npi.RunTimeTicks ?? 0) / TICKS_PER_MS),
    };
    state.posMs = Math.round((active.PlayState?.PositionTicks ?? 0) / TICKS_PER_MS);

    // Resolve the release fingerprint via the plugin — the browser cannot read
    // the file's bytes, so the plugin computes the moviehash for us (R04). Falls
    // back to jf:ItemId if the plugin isn't installed.
    try {
      const fpRes = await fetch(`${jf}/Cleanyfin/Fingerprint?itemId=${encodeURIComponent(npi.Id)}`, {
        headers: { 'X-Emby-Token': jfTokenEl.value },
      });
      state.fp = fpRes.ok ? ((await fpRes.json()) as { Fingerprint: string }).Fingerprint : `jf:${npi.Id}`;
    } catch {
      state.fp = `jf:${npi.Id}`;
    }

    nowPlayingEl.textContent = `${state.item.name}  ·  fp: ${state.fp}`;
    positionEl.textContent = (state.posMs / 1000).toFixed(3);
    setStatus('connected');
  } catch (err) {
    setStatus(`connect error: ${(err as Error).message} (CORS? see README)`, false);
  }
}

$<HTMLButtonElement>('connectBtn').addEventListener('click', () => {
  if (state.timer !== undefined) {
    window.clearInterval(state.timer);
  }
  // A new connection may be a different person: forget who was signed in and which TV they chose.
  state.meId = null;
  state.chosenSessionId = null;
  sessionPickEl.replaceChildren();
  sessionPickRowEl.hidden = true;
  void poll();
  state.timer = window.setInterval(() => void poll(), 1000);
});

$<HTMLButtonElement>('markInBtn').addEventListener('click', () => {
  state.inMs = state.posMs;
  inMsEl.textContent = String(state.inMs);
});

$<HTMLButtonElement>('markOutBtn').addEventListener('click', () => {
  state.outMs = state.posMs;
  outMsEl.textContent = String(state.outMs);
});

$<HTMLButtonElement>('submitBtn').addEventListener('click', async () => {
  if (!state.item) {
    setStatus('no item playing', false);
    return;
  }
  if (state.inMs === null || state.outMs === null || state.outMs <= state.inMs) {
    setStatus('mark IN then OUT (out must be after in)', false);
    return;
  }
  const target = { apiBase: apiBaseEl.value, jfBase: jfBaseEl.value, jfToken: jfTokenEl.value };
  const req = prepareSubmission(target, {
    itemId: state.item.id,
    startMs: state.inMs,
    endMs: state.outMs,
    category: categoryEl.value,
    severity: Number(severityEl.value),
    action: actionEl.value,
  }, {
    key: hubKey,
    fingerprint: state.fp ?? `jf:${state.item.id}`,
    durationMs: state.item.runtimeMs,
    nowMs: Date.now(),
    nonce: newNonce(),
  });
  try {
    const res = await fetch(req.url, { method: req.method, headers: req.headers, body: req.body });
    const text = await res.text();
    resultEl.textContent = `HTTP ${res.status} (${req.via === 'hub' ? `signed as ${hubKey.keyId}` : 'via Jellyfin'})\n${text}`;
    setStatus(res.ok ? 'segment submitted' : `submit failed (${res.status})`, res.ok);
  } catch (err) {
    resultEl.textContent = String(err);
    setStatus(`submit error: ${(err as Error).message} (CORS? see README)`, false);
  }
});
