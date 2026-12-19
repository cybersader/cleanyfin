import { $, fmt, loginForm, marking, session, signOut, streamUrl } from './common.js';
import { STANDARD_NOTE, captureBracket, parseTime, publishMessage } from './review-core.js';

// The closed core list, in the order the 1-9 keys pick them (same enum as annotation-snapshot-v1).
const CORE = ['profanity', 'sexual_dialogue', 'sex_scene', 'nudity', 'violence', 'gore', 'disturbing', 'substance_use', 'crude'];
const HINT = { language: 'profanity', violence: 'violence' };

const video = $('video');
const state = {
  me: null, itemId: null, detail: null, mark: null, frame: null, inMs: null, outMs: null,
  fps: null, clock: null, timingRow: null, timingFault: null, chain: Promise.resolve(),
  // Standard browser timing: the capture a new mark is placed from, and why the preview cannot play here.
  captureRef: null, videoError: null,
};
// ?measure=1 keeps frame stepping on an unmeasured browser, so the timing harness can measure it.
const MEASURING = new URLSearchParams(location.search).get('measure') === '1';
const HAS_FRAME_CALLBACK = typeof HTMLVideoElement !== 'undefined' && 'requestVideoFrameCallback' in HTMLVideoElement.prototype;
document.body.dataset.busy = '0';
const status = (text, result = '') => {
  const el = $('editStatus');
  el.textContent = text;
  el.dataset.result = result;
};

// ---------------- the browser's frame timing: measured, or refinement is refused ----------------

/** Which browser this is, in the terms the timing register records. */
function browserTuple() {
  const ua = navigator.userAgent;
  const mode = /HeadlessChrome/.test(ua) ? 'headless' : 'headed';
  const brands = navigator.userAgentData?.brands ?? [];
  const chromium = brands.find((b) => b.brand === 'Chromium');
  const platform = navigator.userAgentData?.platform || (/Linux/.test(ua) ? 'Linux' : /Windows/.test(ua) ? 'Windows' : /Mac OS X/.test(ua) ? 'macOS' : 'unknown');
  if (chromium) return { engine: 'Chromium', major: Number(chromium.version), platform, mode };
  const m = ua.match(/(Firefox|Version)\/(\d+)/);
  if (m) return { engine: m[1] === 'Firefox' ? 'Firefox' : 'WebKit', major: Number(m[2]), platform, mode };
  return { engine: 'unknown', major: 0, platform, mode };
}

async function loadTiming() {
  const res = await marking('timing');
  const t = browserTuple();
  const rows = res.status === 200 && Array.isArray(res.body?.rows) ? res.body.rows : [];
  state.tuple = t;
  document.body.dataset.browser = JSON.stringify(t);
  state.timingRows = rows.filter((r) => r.result === 'pass' && r.engine === t.engine && r.major === t.major &&
    r.platform === t.platform && r.mode === t.mode);
}

function timingVerdict() {
  const t = state.tuple;
  const who = `${t.engine} ${t.major} (${t.platform}, ${t.mode})`;
  // Not frame-qualified here: once the file is verified, marks are placed on standard browser timing instead.
  const standard = (why, verdictState = 'standard') => ({ ok: false, standard: true, text: `${STANDARD_NOTE} ${why}`.trim(), state: verdictState });
  if (state.timingFault && state.detail?.binding) return standard(`Exact boundaries are off: ${state.timingFault}.`, 'fault');
  const e = state.detail?.edition;
  if (!state.detail?.binding && e && (e.state === 'queued' || e.state === 'verifying')) {
    const pct = e.bytesTotal > 0 ? ` ${Math.floor((100 * e.bytesDone) / e.bytesTotal)}%` : '';
    const why = e.reason === 'FileSignalsChanged' ? 'This file changed on disk. Checking it again' : 'Checking that this is the exact file being reviewed';
    return { ok: false, text: `${why}${pct}… Marks can be placed when the check finishes.`, state: 'verifying' };
  }
  if (!state.detail?.binding) return { ok: false, text: `No verified file identity for this title (${state.detail?.bindingRefusal ?? 'unknown'}); marks cannot be placed.`, state: 'unbound' };
  if (!state.fps) return standard('This title has no known frame rate.');
  const row = state.timingRows.find((r) => r.frameRates.some((f) => Math.abs(f - state.fps) < 1e-6));
  state.timingRow = row ?? null;
  if (!row) return standard(`Frame timing has not been measured for ${who} at ${state.fps} fps.`);
  if (state.videoError) return standard('The preview cannot play in this browser.');
  return { ok: true, text: `Frame timing measured for ${who} at ${state.fps} fps (${row.framesChecked} frames, ${row.mismatches} off).`, state: 'measured' };
}

// ---------------- source clock ----------------

/** Browser media time (s) → source ms, through the binding's video track anchor. */
function sourceMs(mediaTime) {
  const c = state.clock;
  return c.anchorSourceMs + mediaTime * 1000 - (c.anchorPts * c.timeBase[0] * 1000) / c.timeBase[1];
}
function mediaTimeOf(ms) {
  const c = state.clock;
  return (ms - c.anchorSourceMs) / 1000 + (c.anchorPts * c.timeBase[0]) / c.timeBase[1];
}
const frameStart = (n) => (n * 1000) / state.fps;
const lastFrame = () => Math.max(0, Math.ceil((state.detail.binding.durationMs * state.fps) / 1000) - 1);
const frameAt = (ms) => Math.floor((ms * state.fps) / 1000 + 1e-9);

function presented(timeoutMs = 3000) {
  return new Promise((resolve, reject) => {
    let done = false;
    const id = video.requestVideoFrameCallback((_, meta) => { done = true; resolve(meta); });
    setTimeout(() => { if (!done) { video.cancelVideoFrameCallback(id); reject(new Error('no frame was presented')); } }, timeoutMs);
  });
}

/** Shows exactly frame n, and checks the browser really presented that frame. */
function showFrame(n) {
  state.chain = state.chain.then(async () => {
    if (!state.fps || !state.clock) return;
    n = Math.min(lastFrame(), Math.max(0, n));
    document.body.dataset.busy = '1';
    try {
      video.pause();
      if (state.frame === n && !video.seeking) return;
      const shown = presented();
      video.currentTime = mediaTimeOf(frameStart(n) + 500 / state.fps);
      const meta = await shown;
      const exact = (sourceMs(meta.mediaTime) * state.fps) / 1000;
      const k = Math.round(exact);
      if (Math.abs(exact - k) > 0.02 || k !== n) state.timingFault = `asked for frame ${n}, the browser presented ${exact.toFixed(3)}`;
      state.frame = k;
    } catch (err) {
      state.timingFault = err.message;
    } finally {
      document.body.dataset.busy = '0';
      render();
    }
  });
  return state.chain;
}

function nudge(ms) {
  if (state.frame == null) return;
  return showFrame(frameAt(frameStart(state.frame) + ms));
}

function goTo(text) {
  const t = text.trim();
  if (!frameNav()) {
    if (/^#\d+$/.test(t) && state.fps) return seekMs(frameStart(Number(t.slice(1))));
    const ms = parseTime(t);
    if (ms != null) seekMs(ms);
    return;
  }
  if (/^#\d+$/.test(t)) return showFrame(Number(t.slice(1)));
  const m = t.match(/^(?:(\d+):)?(\d+)(?:\.(\d{1,3}))?$/);
  if (!m) return;
  const ms = (Number(m[1] ?? 0) * 60 + Number(m[2])) * 1000 + Number((m[3] ?? '0').padEnd(3, '0'));
  return showFrame(frameAt(ms));
}

// ---------------- standard browser timing ----------------

function standardMode() {
  return Boolean(state.detail) && timingVerdict().standard === true;
}

/** Frame-checked stepping: on measured timing, or while the harness measures this browser. */
function frameNav() {
  if (!state.detail || !state.fps || !state.clock || !HAS_FRAME_CALLBACK || state.videoError) return false;
  return timingVerdict().ok || MEASURING;
}

const durationMs = () => state.detail?.binding?.durationMs || state.detail?.item?.runtimeMs || null;
const clampMs = (ms) => Math.max(0, Math.min(Math.round(ms), durationMs() ?? Number.MAX_SAFE_INTEGER));

/** Where the preview is now, in source ms (through the video track's anchor when the file is verified). */
function currentMs() {
  if (state.videoError || !Number.isFinite(video.currentTime)) return null;
  return clampMs(state.clock ? sourceMs(video.currentTime) : video.currentTime * 1000);
}

function seekMs(ms) {
  if (state.videoError) return;
  const target = clampMs(ms);
  video.currentTime = Math.max(0, state.clock ? mediaTimeOf(target) : target / 1000);
  render();
}

/** Moves by ms: whole frames on measured timing, plain playback time on standard timing (no frame check). */
function nudgeBy(ms) {
  if (!frameNav()) {
    const now = currentMs();
    if (now != null) seekMs(now + ms);
    return;
  }
  return nudge(ms);
}

function stepFrame(delta) {
  if (!frameNav()) return nudgeBy(delta * (state.fps ? 1000 / state.fps : 40));
  return showFrame((state.frame ?? (delta > 0 ? -1 : 0)) + delta);
}

const bracket = (c) => captureBracket(c).map(clampMs);

/** Standard timing: start and end from a capture, ready to tighten; a new mark will be placed from it. */
function seedFromCapture(c, newMark) {
  [state.inMs, state.outMs] = bracket(c);
  if (newMark) {
    state.mark = null;
    state.captureRef = c.ref;
    if (!$('category').value) $('category').value = HINT[c.category] ?? (CORE.includes(c.category) ? c.category : '');
  }
  seekMs(state.inMs);
  status(`Start and end set from the phone capture (${fmt(state.inMs, true)} to ${fmt(state.outMs, true)}). Tighten them, then Propose.`, 'seeded');
  renderLists();
  render();
}

function typed(which) {
  const input = $(which === 'in' ? 'startEdit' : 'endEdit');
  if (!input.value.trim()) return;
  const ms = parseTime(input.value);
  if (ms == null) { status(`Not a time: "${input.value}". Use mm:ss, hh:mm:ss or mm:ss.mmm.`, 'refused'); return; }
  if (which === 'in') state.inMs = clampMs(ms); else state.outMs = clampMs(ms);
  render();
}

// ---------------- render ----------------

function canEdit() {
  const m = state.mark;
  if (!m && state.captureRef && state.me?.mayMark) return true;
  if (!m || !state.me) return false;
  return state.me.mayReview || (state.me.mayMark && m.provenance.by === state.me.user && m.state === 'proposed');
}

function render() {
  const verdict = state.detail ? timingVerdict() : { ok: false, text: '', state: 'none' };
  const timing = $('timing');
  const again = state.detail?.reviewAgain > 0
    ? `File changed: ${state.detail.reviewAgain} mark(s) were made on another copy of this title. Review again: withdraw or reject each one marked FILE CHANGED, then mark this copy; publishing is refused until then. `
    : '';
  timing.textContent = again + verdict.text;
  timing.dataset.state = verdict.state;
  document.body.dataset.reviewAgain = String(state.detail?.reviewAgain ?? 0);
  const readout = $('frameReadout');
  if (state.frame != null && state.fps) {
    const ms = frameStart(state.frame);
    readout.textContent = `frame ${state.frame}, ${fmt(ms, true)} source`;
    readout.dataset.frame = String(state.frame);
    readout.dataset.ms = String(Math.floor(ms));
  }
  const standard = verdict.standard === true;
  if (state.detail && !frameNav()) {
    const now = currentMs();
    readout.textContent = now == null ? 'no preview' : `${fmt(now, true)} browser time`;
    readout.dataset.ms = now == null ? '' : String(now);
  }
  const refine = (verdict.ok || standard) && canEdit();
  for (const id of ['setIn', 'setOut', 'proposeBtn']) $(id).disabled = !refine;
  if (state.videoError) for (const id of ['setIn', 'setOut']) $(id).disabled = true;
  // A cut promises zero leaked frames, which only frame-qualified timing can back. Skip, mute and mark stay open.
  const cut = $('action').querySelector('option[value="cut"]');
  cut.disabled = standard;
  if (standard && $('action').value === 'cut') $('action').value = 'skip';
  $('typedBounds').hidden = !standard;
  // Typed bounds replace the read-only values on screen; the values stay in the page for assistive tech and tests.
  $('inMs').classList.toggle('sr-only', standard);
  $('outMs').classList.toggle('sr-only', standard);
  $('startEdit').disabled = $('endEdit').disabled = !refine;
  for (const [id, ms] of [['startEdit', state.inMs], ['endEdit', state.outMs]]) {
    if (document.activeElement !== $(id)) $(id).value = ms == null ? '' : fmt(ms, true);
  }
  $('proposeBtn').disabled = !refine || state.inMs == null || state.outMs == null || state.outMs <= state.inMs;
  document.body.dataset.timingMode = verdict.ok ? 'exact' : standard ? 'standard' : 'none';
  const decide = Boolean(state.me?.mayReview && state.mark?.state === 'proposed');
  $('acceptBtn').disabled = !decide;
  $('rejectBtn').disabled = !decide;
  $('acceptBtn').hidden = !state.me?.mayReview;
  $('rejectBtn').hidden = !state.me?.mayReview;
  $('publishBtn').hidden = !state.me?.mayReview;
  $('publishSection').hidden = !state.me?.mayReview;
  $('publishBtn').disabled = !state.detail?.binding;
  $('inMs').textContent = state.inMs == null ? '–' : `${fmt(state.inMs, true)} (${state.inMs} ms)`;
  $('outMs').textContent = state.outMs == null ? '–' : `${fmt(state.outMs, true)} (${state.outMs} ms)`;
  const m = state.mark;
  $('markTitle').textContent = m ? `${m.ref.slice(0, 13)}… rev ${m.rev}, ${m.state}${m.boundsSource === 'capture-window' ? ', rough' : ''}` : '(choose a mark)';
  if (!m && state.captureRef) $('markTitle').textContent = '(new mark from a phone capture)';
  document.body.dataset.refine = refine ? '1' : '0';
}

const piece = (tag, cls, text, dataState) => {
  const el = document.createElement(tag);
  if (cls) el.className = cls;
  el.textContent = text;
  if (dataState) el.dataset.state = dataState;
  return el;
};

/** Enter or Space on a focused row does what a click does, and never reaches the page shortcuts. */
function pickable(el, onPick) {
  el.tabIndex = 0;
  el.addEventListener('keydown', (e) => {
    if (e.target !== el || (e.key !== 'Enter' && e.key !== ' ')) return;
    e.preventDefault();
    e.stopPropagation();
    onPick();
  });
}

/** A list row: the first span holds the row's words (space-separated pieces), then any row buttons. */
function li(pieces, buttons = [], onClick) {
  const el = document.createElement('li');
  const span = document.createElement('span');
  pieces.filter(Boolean).forEach((p, i) => { if (i) span.append(' '); span.append(p); });
  el.append(span);
  for (const [label, fn, cls] of buttons) {
    const b = document.createElement('button');
    b.textContent = label;
    b.className = `small ${cls ?? ''}`.trim();
    b.addEventListener('click', (e) => { e.stopPropagation(); void fn(); });
    el.append(b);
  }
  if (onClick) { el.classList.add('pick'); el.addEventListener('click', onClick); pickable(el, onClick); }
  return el;
}

function renderLists() {
  const d = state.detail;
  $('captureCount').textContent = String(d.captures.length);
  $('captures').replaceChildren(...d.captures.map((c) => {
    const at = c.kind === 'span' ? `${fmt(c.atMs)}–${fmt(c.endAtMs)}` : `≈${fmt(c.atMs)}`;
    const go = () => (standardMode() ? seedFromCapture(c, state.me.mayMark) : showFrame(frameAt(Math.max(0, c.atMs - c.window.beforeMs))));
    const buttons = [['Go', go]];
    if (state.me.mayMark) buttons.push(['Draft mark', () => draft(c.ref)]);
    return li([
      piece('time', 'mono', at),
      piece('span', 'what', `${c.category ?? 'no category'}${c.clock.kind === 'filtered' ? ', filtered clock' : ''}`),
      piece('span', 'by', c.author.slice(8, 16)),
    ], buttons);
  }));
  // On standard timing, clicking a capture (or Enter / Space on it) sets start and end from it.
  for (const [i, c] of d.captures.entries()) {
    const el = $('captures').children[i];
    const pick = () => { if (standardMode()) seedFromCapture(c, state.me.mayMark); };
    el.dataset.ref = c.ref;
    el.classList.toggle('pick', standardMode());
    el.classList.toggle('selected', state.captureRef === c.ref && !state.mark);
    el.addEventListener('click', pick);
    if (standardMode()) pickable(el, pick);
  }
  $('markCount').textContent = String(d.marks.length);
  $('marks').replaceChildren(...d.marks.map((m) => {
    const what = m.category ? `${m.category}${m.subcategory ? ` (${m.subcategory})` : ''}, severity ${m.severity}, ${m.action}` : 'not classified';
    const el = li([
      piece('time', 'mono', `${fmt(m.startMs, true)}–${fmt(m.endMs, true)}`),
      piece('span', 'what', what),
      piece('span', 'pill', m.boundsSource === 'capture-window' ? `${m.state}, rough` : m.state, m.state),
      m.fileChanged ? piece('span', 'flag', 'FILE CHANGED, review again') : null,
    ], [], () => select(m.ref));
    el.dataset.ref = m.ref;
    if (state.mark?.ref === m.ref) el.classList.add('selected');
    return el;
  }));
}

// ---------------- actions ----------------

async function loadItem(itemId, keepMark) {
  state.itemId = itemId;
  const res = await marking(`items/${itemId}`);
  if (res.status !== 200) { status(`Cannot open this title (${res.refusal ?? res.status}).`, 'refused'); return; }
  const first = !state.detail || state.detail.item.itemId !== itemId;
  state.detail = res.body;
  state.fps = res.body.item.frameRate;
  state.clock = res.body.binding?.tracks.find((t) => t.kind === 'video') ?? null;
  if (first) {
    document.body.dataset.ready = '0';
    state.frame = null;
    state.captureRef = null;
    state.videoError = null;
    video.closest('.player')?.classList.remove('unplayable');
    $('videoNote').hidden = true;
    video.src = streamUrl(itemId);
    // A file this browser cannot decode (MKV, HEVC, AC-3 ...) must not stop the review: marks can still be typed.
    await new Promise((resolve) => {
      const done = () => { video.removeEventListener('loadeddata', done); video.removeEventListener('error', done); resolve(); };
      video.addEventListener('loadeddata', done);
      video.addEventListener('error', done);
    });
    if (frameNav()) await showFrame(0);
    document.body.dataset.ready = '1';
  }
  else if (frameNav() && state.frame == null) await showFrame(0);
  state.mark = keepMark ? state.detail.marks.find((m) => m.ref === keepMark) ?? null : null;
  renderLists();
  render();
  // The file check runs in the background on the server; look again until it settles.
  if (['queued', 'verifying'].includes(res.body.edition?.state)) {
    clearTimeout(state.editionPoll);
    state.editionPoll = setTimeout(() => { if (state.itemId === itemId) void loadItem(itemId, state.mark?.ref); }, 2000);
  }
}

function select(ref) {
  const m = state.detail.marks.find((x) => x.ref === ref);
  state.mark = m ?? null;
  if (!m) return;
  state.captureRef = null;
  const capture = state.detail.captures.find((c) => m.provenance.from.includes(c.ref));
  $('category').value = m.category ?? HINT[capture?.category] ?? (CORE.includes(capture?.category) ? capture.category : '');
  $('subcategory').value = m.subcategory ?? '';
  $('severity').value = String(m.severity ?? 2);
  $('action').value = m.action ?? 'skip';
  state.inMs = m.boundsSource === 'reviewer' ? m.startMs : null;
  state.outMs = m.boundsSource === 'reviewer' ? m.endMs : null;
  if (standardMode()) {
    // A rough draft starts from its phone capture's bracket, so there is something to tighten at once.
    if (state.inMs == null && capture) [state.inMs, state.outMs] = bracket(capture);
  }
  if (!frameNav()) {
    renderLists();
    render();
    seekMs(state.inMs ?? m.startMs);
    return;
  }
  renderLists();
  render();
  void showFrame(frameAt(m.startMs));
}

async function draft(captureRef) {
  const res = await marking('marks', { method: 'POST', body: { captureRef } });
  if (res.status !== 201) { status(`Not drafted: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status('Draft made from the capture. Step to the first and last affected frame.', 'drafted');
  await loadItem(state.itemId, res.body.ref);
  select(res.body.ref);
}

function setIn() {
  if ($('setIn').disabled) return;
  if (!frameNav()) { const now = currentMs(); if (now != null) { state.inMs = now; render(); } return; }
  if (state.frame == null) return;
  state.inMs = Math.floor(frameStart(state.frame));
  render();
}

function setOut() {
  if ($('setOut').disabled) return;
  if (!frameNav()) { const now = currentMs(); if (now != null) { state.outMs = now; render(); } return; }
  if (state.frame == null) return;
  // The end is exclusive: the start of the frame after the last affected one.
  state.outMs = Math.ceil(frameStart(state.frame + 1));
  render();
}

async function propose() {
  if ($('proposeBtn').disabled) return;
  const m = state.mark;
  const exact = { startMs: state.inMs, endMs: state.outMs, severity: Number($('severity').value), action: $('action').value };
  if ($('category').value) exact.category = $('category').value;
  if ($('subcategory').value.trim()) exact.subcategory = $('subcategory').value.trim();
  if (!m) {
    // Standard timing, no mark yet: place one straight from the chosen phone capture at these bounds.
    const res = await marking('marks', { method: 'POST', body: { captureRef: state.captureRef, exact } });
    if (res.status !== 201) { status(`Not saved: ${res.refusal ?? res.status}.`, 'refused'); return; }
    status(`Proposed rev ${res.body.rev}: ${fmt(res.body.startMs, true)}–${fmt(res.body.endMs, true)}.`, 'proposed');
    state.captureRef = null;
    await loadItem(state.itemId, res.body.ref);
    return;
  }
  const body = { rev: m.rev, ...exact };
  const res = await marking(`marks/${encodeURIComponent(m.ref)}`, { method: 'PUT', body });
  if (res.status !== 200) { status(`Not saved: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status(`Proposed rev ${res.body.rev}: ${fmt(res.body.startMs, true)}–${fmt(res.body.endMs, true)}.`, 'proposed');
  await loadItem(state.itemId, m.ref);
}

async function decide(kind) {
  const m = state.mark;
  if (!m || $(`${kind}Btn`).disabled) return;
  const res = await marking(`marks/${encodeURIComponent(m.ref)}/${kind}`, { method: 'POST', body: { rev: m.rev } });
  if (res.status !== 200) { status(`Not ${kind}ed: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status(`${kind === 'accept' ? 'Accepted' : 'Rejected'} rev ${m.rev} (audit #${res.body.seq}).`, `${kind}ed`);
  await loadItem(state.itemId, m.ref);
}

async function publish() {
  const res = await marking(`items/${state.itemId}/publish`, { method: 'POST', body: {} });
  if (res.status !== 200) { status(`Not published: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status(publishMessage(res.body), 'published');
}

// ---------------- wiring ----------------

$('category').replaceChildren(new Option('(choose)', ''), ...CORE.map((c, i) => new Option(`${i + 1}. ${c.replace('_', ' ')}`, c)));
$('backFrame').addEventListener('click', () => stepFrame(-1));
$('fwdFrame').addEventListener('click', () => stepFrame(1));
$('back100').addEventListener('click', () => nudgeBy(-100));
$('fwd100').addEventListener('click', () => nudgeBy(100));
$('back1s').addEventListener('click', () => nudgeBy(-1000));
$('fwd1s').addEventListener('click', () => nudgeBy(1000));
$('startEdit').addEventListener('change', () => typed('in'));
$('endEdit').addEventListener('change', () => typed('out'));
$('action').addEventListener('change', () => render());
$('playBtn').addEventListener('click', () => (video.paused ? video.play() : video.pause()));
$('goForm').addEventListener('submit', (e) => { e.preventDefault(); void goTo($('goTo').value); $('goTo').blur(); });
$('setIn').addEventListener('click', setIn);
$('setOut').addEventListener('click', setOut);
$('proposeBtn').addEventListener('click', () => void propose());
$('acceptBtn').addEventListener('click', () => void decide('accept'));
$('rejectBtn').addEventListener('click', () => void decide('reject'));
$('publishBtn').addEventListener('click', () => void publish());
$('itemSelect').addEventListener('change', (e) => { if (e.target.value) void loadItem(e.target.value); });
$('signOutBtn').addEventListener('click', async () => { await signOut(); location.reload(); });
video.addEventListener('play', () => { $('playBtn').textContent = 'Pause'; });
video.addEventListener('pause', () => { $('playBtn').textContent = 'Play'; });
// Standard timing reads the playback clock, so keep the readout current while it plays or seeks.
for (const ev of ['timeupdate', 'seeked']) video.addEventListener(ev, () => { if (state.detail && !frameNav()) render(); });
video.addEventListener('loadeddata', () => { video.closest('.player')?.classList.remove('unplayable'); });
video.addEventListener('error', () => {
  const code = video.error?.code;
  state.videoError = code === 4 ? 'format not supported' : code === 3 ? 'decode error' : code === 2 ? 'network error' : 'cannot play';
  video.closest('.player')?.classList.add('unplayable');
  const note = $('videoNote');
  note.textContent = `Direct preview is not playable in this browser (${state.videoError}; files such as MKV, HEVC or AC-3 often are not). ` +
    'You can still type start and end times, use phone captures, and propose, accept and publish marks.';
  note.hidden = false;
  if (state.detail) render();
});
// While playing, follow the presented frame; stepping resumes from wherever it stopped.
function follow(_, meta) {
  if (!video.paused && frameNav()) { state.frame = Math.round((sourceMs(meta.mediaTime) * state.fps) / 1000); render(); }
  video.requestVideoFrameCallback(follow);
}
if (HAS_FRAME_CALLBACK) video.requestVideoFrameCallback(follow);

// Page shortcuts never take a key meant for a focused control, a disclosure or the sign-in form.
const OWN_KEYS = 'input, textarea, select, button, a[href], summary, [contenteditable]:not([contenteditable="false"])';
function shortcutTarget(e) {
  const t = e.target;
  if (e.ctrlKey || e.metaKey || e.altKey || e.defaultPrevented) return false;
  if (t instanceof HTMLInputElement || t instanceof HTMLTextAreaElement || t instanceof HTMLSelectElement ||
      t instanceof HTMLButtonElement || t instanceof HTMLAnchorElement) return false;
  if (t instanceof Element && (t.closest(OWN_KEYS) || t.isContentEditable)) return false;
  return Boolean(state.me && session()) && $('login').hidden;
}

document.addEventListener('keydown', (e) => {
  if (!shortcutTarget(e)) return;
  const k = e.key;
  const acts = {
    ',': () => stepFrame(-1), '.': () => stepFrame(1),
    '[': () => nudgeBy(-100), ']': () => nudgeBy(100), i: setIn, I: setIn, o: setOut, O: setOut,
    Enter: () => propose(), a: () => decide('accept'), A: () => decide('accept'),
    s: () => { $('severity').value = String((Number($('severity').value) + 1) % 4); },
    S: () => { $('severity').value = String((Number($('severity').value) + 1) % 4); },
    ' ': () => (video.paused ? video.play() : video.pause()),
  };
  if (/^[1-9]$/.test(k)) { $('category').value = CORE[Number(k) - 1]; e.preventDefault(); return; }
  if (acts[k]) { e.preventDefault(); void acts[k](); }
});

async function showTestPlayback() {
  const reply = await marking('test-playback');
  if (reply.status !== 200) { $('testStatus').textContent = 'Could not read test playback policy.'; return; }
  const { enabled, canChange, reports } = reply.body;
  $('testPanel').hidden = !(canChange || enabled);
  $('testControl').hidden = !canChange;
  $('testPlayback').checked = enabled;
  $('testStatus').textContent = !enabled ? 'Off.' : reports.length ? 'On for the measured layouts below only.' : 'On. No measured layouts are available.';
  $('testReports').replaceChildren(...reports.map(r => {
    const li = document.createElement('li');
    li.textContent = `${r.layout}, ${r.player}. Silence: ${r.silence}; pop: ${r.pop}; picture: ${r.picture}; sync: ${r.sync}; kept sound lost: ${r.loss}.`;
    return li;
  }));
}
$('testPlayback').addEventListener('change', async e => {
  const input = e.currentTarget;
  input.disabled = true;
  try {
    const r = await marking('test-playback/' + (input.checked ? 'on' : 'off'), { method: 'POST' });
    await showTestPlayback();
    if (r.status !== 204) $('testStatus').textContent = 'Policy change refused.';
  } finally { input.disabled = false; }
});

loginForm('Browser', async () => {
  const me = await marking('me');
  if (me.status !== 200) { status(`Cannot use marking (${me.refusal ?? me.status}).`, 'refused'); return; }
  state.me = me.body;
  $('who').replaceChildren(session()?.name ?? '', ' ', piece('span', 'pill', me.body.roles.join(', ') || 'no role'));
  await showTestPlayback();
  await loadTiming();
  const items = await marking('items');
  for (const it of items.body?.items ?? []) $('itemSelect').append(new Option(`${it.name} (${it.captures} captures, ${it.marks} marks)`, it.itemId));
  const wanted = new URLSearchParams(location.search).get('item');
  if (wanted) { $('itemSelect').value = wanted; await loadItem(wanted); }
  render();
});
