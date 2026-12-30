import { $, fmt, loginForm, marking, markingBlob, moviePlayer, pictureKeeper, session, stillOf, signOut } from './common.js';
import {
  STANDARD_NOTE, auditionWindow, captureBracket, edgeFinderAnchorMs, edgeFinderConfirmMessage,
  effectiveMuted, formatEdgeFinderOutcome, formatEdgeFinderRefusal, isEdgePictureCategory,
  isExternalImportMark, needsContextCheck, nextMarkInQueue, nextUnreviewedMark, parseTime,
  publishMessage, shouldSimulateMute, triageStats,
} from './tools-core.js';

// The closed core list, in the order the 1-9 keys pick them (same enum as annotation-snapshot-v1).
const CORE = ['profanity', 'sexual_dialogue', 'sex_scene', 'nudity', 'violence', 'gore', 'disturbing', 'substance_use', 'crude'];
const HINT = { language: 'profanity', violence: 'violence', sex_nudity: 'nudity' };

const video = $('video');
const player = moviePlayer(video);
const picture = pictureKeeper(video, video.closest('.player'), {
  getStill: (t, signal) => stillOf(state.itemId, t, state.fps, signal),
  converted: () => player.converted,
});
const audioPreview = $('audioPreview');
const state = {
  me: null, itemId: null, detail: null, mark: null, frame: null, inMs: null, outMs: null,
  fps: null, clock: null, timingRow: null, timingFault: null, chain: Promise.resolve(),
  // Standard browser timing: the capture a new mark is placed from, and why the preview cannot play here.
  captureRef: null, videoError: null,
  // Audio auditioning and simulated mute preview state.
  userMuted: false, previewMute: false, looping: false, loopMode: null,
  loopStartMs: null, loopEndMs: null, audioStartMs: null, audioEndMs: null,
  audioCacheKey: null, audioObjectUrl: null, audioGen: 0, audioAbort: null, rafId: null,
  // Subtitle profanity scan state (ephemeral preview text never leaves the browser).
  subTracks: [], subSuggestions: [], subChecked: new Set(), subUploadText: null, subItemId: null, libTimer: null, libGen: 0,
  // Ephemeral in-session cue quotes/flags keyed by mark ref (never persisted to disk or Hub).
  markContext: new Map(),
  // MCF/EDL import preview state.
  importFormat: null, importEntries: [], importChecked: new Set(), importItemId: null,
  // Hub share in-flight lock so edition polls or selection changes cannot re-enable double submits.
  hubSharing: false,
  // Local Hub catalog candidate discovery and opt-in title linking state.
  hubCandidates: null, hubCandidatesLoading: false, hubCandidatesGen: 0, hubLinkTitleTouched: false, hubPublishingTitle: false,
  // Active TV-to-phone handoff banner state and race-guard generation counter.
  handoff: null, handoffGen: 0,
  // Edge finder search and admin settings state.
  edgeSearching: false, edgeAbort: null, edgePending: null, edgeGen: 0,
  edgeHasKey: false, edgeSaving: false,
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
  resetEdgeFinder();
  [state.inMs, state.outMs] = bracket(c);
  if (newMark) {
    state.mark = null;
    state.captureRef = c.ref;
    $('category').value = HINT[c.category] ?? (CORE.includes(c.category) ? c.category : '');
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

// ---------------- audio auditioning & simulated mute preview ----------------

function activeSpan() {
  if (state.inMs != null && state.outMs != null && state.outMs > state.inMs) return [state.inMs, state.outMs];
  if (state.mark && state.mark.endMs > state.mark.startMs) return [state.mark.startMs, state.mark.endMs];
  return [null, null];
}

function updateAudioControls() {
  const soundBtn = $('soundBtn');
  const previewBtn = $('previewMuteBtn');
  const auditionBtn = $('auditionBtn');
  soundBtn.setAttribute('aria-pressed', state.userMuted ? 'false' : 'true');
  soundBtn.textContent = state.userMuted ? 'Sound: muted (U)' : 'Sound: on (U)';
  previewBtn.setAttribute('aria-pressed', state.previewMute ? 'true' : 'false');
  previewBtn.textContent = state.previewMute ? 'Preview mute: on (T)' : 'Preview mute (T)';
  const [spanIn, spanOut] = activeSpan();
  auditionBtn.disabled = !state.itemId || spanIn == null || spanOut == null || spanOut <= spanIn;
  auditionBtn.setAttribute('aria-pressed', state.looping ? 'true' : 'false');
  auditionBtn.textContent = state.looping ? 'Stop loop (L)' : 'Audition clip (L)';
}

function applyAudioMuteState() {
  const [spanIn, spanOut] = activeSpan();
  const videoNow = !state.videoError && !video.paused ? currentMs() : null;
  const audioNow = state.audioStartMs != null && !audioPreview.paused
    ? state.audioStartMs + audioPreview.currentTime * 1000
    : null;
  const simVideo = shouldSimulateMute(videoNow, spanIn, spanOut, state.previewMute);
  const simAudio = shouldSimulateMute(audioNow, spanIn, spanOut, state.previewMute);
  video.muted = effectiveMuted(state.userMuted, simVideo);
  audioPreview.muted = effectiveMuted(state.userMuted, simAudio);
  $('previewMuteBtn').dataset.simMuted = (simVideo || simAudio) ? '1' : '0';
  $('audioMuteBadge').hidden = !simAudio;
  if (state.looping && state.loopMode === 'video' && !video.paused && videoNow != null &&
      state.loopEndMs != null && state.loopStartMs != null && videoNow >= state.loopEndMs) {
    seekMs(state.loopStartMs);
  }
}

function muteTick() {
  state.rafId = null;
  applyAudioMuteState();
  if (!video.paused || !audioPreview.paused) {
    state.rafId = requestAnimationFrame(muteTick);
  }
}

function ensureMuteTick() {
  applyAudioMuteState();
  if (state.rafId == null && (!video.paused || !audioPreview.paused)) {
    state.rafId = requestAnimationFrame(muteTick);
  }
}

function toggleSound() {
  state.userMuted = !state.userMuted;
  applyAudioMuteState();
  updateAudioControls();
}

function togglePreviewMute() {
  state.previewMute = !state.previewMute;
  applyAudioMuteState();
  updateAudioControls();
}

function stopLoop({ pauseMedia = true } = {}) {
  state.looping = false;
  state.loopMode = null;
  state.audioGen++;
  if (state.audioAbort) {
    state.audioAbort.abort();
    state.audioAbort = null;
  }
  if (pauseMedia) {
    video.pause();
    audioPreview.pause();
  }
  applyAudioMuteState();
  updateAudioControls();
}

function releaseAudioClip() {
  stopLoop({ pauseMedia: true });
  if (state.audioObjectUrl) {
    URL.revokeObjectURL(state.audioObjectUrl);
    state.audioObjectUrl = null;
  }
  state.audioCacheKey = null;
  state.audioStartMs = null;
  state.audioEndMs = null;
  audioPreview.removeAttribute('src');
  audioPreview.load();
  $('audioBar').hidden = true;
  $('audioMuteBadge').hidden = true;
}

async function auditionSpan(spanIn, spanOut, { toggle = true } = {}) {
  if (toggle && state.looping) {
    stopLoop();
    return;
  }
  const itemId = state.itemId;
  if (!itemId) return;
  const win = auditionWindow(spanIn, spanOut, durationMs());
  if (!win) {
    status('Choose a mark or set valid start and end times before auditioning.', 'refused');
    return;
  }
  const [winStart, winEnd] = win;
  stopLoop({ pauseMedia: true });
  state.loopStartMs = winStart;
  state.loopEndMs = winEnd;
  if (!state.videoError) seekMs(winStart);

  const key = `${itemId}:${winStart}:${winEnd}`;
  const gen = ++state.audioGen;
  $('audioBar').hidden = false;

  if (state.audioCacheKey === key && state.audioObjectUrl) {
    state.audioStartMs = winStart;
    state.audioEndMs = winEnd;
    state.looping = true;
    state.loopMode = 'audio';
    audioPreview.currentTime = 0;
    $('audioStatus').textContent = `Looping audio clip ${fmt(winStart, true)} to ${fmt(winEnd, true)}`;
    updateAudioControls();
    ensureMuteTick();
    audioPreview.play().catch(() => {});
    return;
  }

  $('audioStatus').textContent = `Loading audio clip ${fmt(winStart, true)} to ${fmt(winEnd, true)}…`;
  const controller = new AbortController();
  state.audioAbort = controller;
  try {
    const res = await markingBlob(`items/${itemId}/audio-preview?startMs=${winStart}&endMs=${winEnd}`, { signal: controller.signal });
    if (gen !== state.audioGen || state.itemId !== itemId) return;
    if (res.status === 200 && res.blob) {
      if (state.audioObjectUrl) URL.revokeObjectURL(state.audioObjectUrl);
      state.audioObjectUrl = URL.createObjectURL(res.blob);
      state.audioCacheKey = key;
      state.audioStartMs = winStart;
      state.audioEndMs = winEnd;
      audioPreview.src = state.audioObjectUrl;
      state.looping = true;
      state.loopMode = 'audio';
      $('audioStatus').textContent = `Looping audio clip ${fmt(winStart, true)} to ${fmt(winEnd, true)}`;
      updateAudioControls();
      ensureMuteTick();
      await audioPreview.play().catch(() => {});
      return;
    }
    if (!state.videoError) {
      $('audioBar').hidden = true;
      state.looping = true;
      state.loopMode = 'video';
      seekMs(winStart);
      updateAudioControls();
      ensureMuteTick();
      await video.play().catch(() => {});
      return;
    }
    $('audioStatus').textContent = `Audio preview unavailable (${res.refusal ?? res.status}).`;
    status(`Audio preview unavailable (${res.refusal ?? res.status}).`, 'refused');
    updateAudioControls();
  } catch (err) {
    if (err?.name === 'AbortError' || gen !== state.audioGen) return;
    if (!state.videoError) {
      $('audioBar').hidden = true;
      state.looping = true;
      state.loopMode = 'video';
      seekMs(winStart);
      updateAudioControls();
      ensureMuteTick();
      await video.play().catch(() => {});
      return;
    }
    $('audioStatus').textContent = 'Audio preview failed to load.';
    updateAudioControls();
  } finally {
    if (state.audioAbort === controller) state.audioAbort = null;
  }
}

function auditionClip({ toggle = true } = {}) {
  const [spanIn, spanOut] = activeSpan();
  if (spanIn == null || spanOut == null || spanOut <= spanIn) {
    if (toggle && state.looping) { stopLoop(); return; }
    status('Choose a mark or set start and end times before auditioning.', 'refused');
    return;
  }
  void auditionSpan(spanIn, spanOut, { toggle });
}

function nudgeOut(deltaMs) {
  if (!canEdit() || state.outMs == null) return;
  let next = clampMs(state.outMs + deltaMs);
  if (state.inMs != null && next <= state.inMs) next = state.inMs + 1;
  state.outMs = next;
  render();
}

function nudgeInOrTransport(deltaMs) {
  if (!state.videoError) return nudgeBy(deltaMs);
  if (!canEdit() || state.inMs == null) return;
  let next = clampMs(state.inMs + deltaMs);
  if (state.outMs != null && next >= state.outMs) next = Math.max(0, state.outMs - 1);
  state.inMs = next;
  render();
}

function contextCheckLabel(flags) {
  const tags = [];
  if (flags.includes('homograph')) tags.push('homograph');
  if (flags.includes('sdh')) tags.push('SDH');
  return tags.length ? `Check context (${tags.join(', ')})` : 'Check context';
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
  updateCommunityNote();
  for (const el of document.querySelectorAll('[data-needs-title]')) el.hidden = Boolean(state.itemId);
  $('publishBtn').disabled = !state.detail?.binding;
  updateHubShareActions();
  $('inMs').textContent = state.inMs == null ? '–' : `${fmt(state.inMs, true)} (${state.inMs} ms)`;
  $('outMs').textContent = state.outMs == null ? '–' : `${fmt(state.outMs, true)} (${state.outMs} ms)`;
  const m = state.mark;
  $('markTitle').textContent = m ? `${m.ref.slice(0, 13)}… rev ${m.rev}, ${m.state}${m.boundsSource === 'capture-window' ? ', rough' : ''}` : '(choose a mark)';
  if (!m && state.captureRef) $('markTitle').textContent = '(new mark from a phone capture)';
  const cueBox = $('cueContext');
  const ctx = m ? state.markContext.get(m.ref) : null;
  if (ctx) {
    cueBox.hidden = false;
    const metaNodes = (ctx.matchedTerms ?? []).map((term) => piece('span', 'sub-term', term));
    if (needsContextCheck(ctx.flags)) metaNodes.push(piece('span', 'pill flag-context', contextCheckLabel(ctx.flags)));
    $('cueContextMeta').replaceChildren(...metaNodes);
    $('cueContextText').textContent = ctx.previewText;
  } else {
    cueBox.hidden = true;
    $('cueContextMeta').replaceChildren();
    $('cueContextText').textContent = '';
  }
  document.body.dataset.refine = refine ? '1' : '0';
  updateTriageBar();
  updateAudioControls();
  applyAudioMuteState();
  updateSubtitleActions();
  updateAcceptAllButton();
  updateInteropActions();
  updateEdgeFinderControls();
}

function updateTriageBar() {
  const bar = $('triageBar');
  const marks = state.detail?.marks ?? [];
  const stats = triageStats(marks);
  bar.hidden = stats.total === 0;
  if (stats.total === 0) return;
  $('triageProgress').textContent = `${stats.reviewed} / ${stats.total} reviewed`;
  $('prevMarkBtn').disabled = stats.total < 2;
  $('nextMarkBtn').disabled = stats.total < 2;
}

function stepQueue(delta) {
  const marks = state.detail?.marks ?? [];
  const nextRef = nextMarkInQueue(marks, state.mark?.ref ?? null, delta);
  if (!nextRef) return;
  select(nextRef);
  const row = $('marks').querySelector(`li[data-ref="${CSS.escape(nextRef)}"]`);
  row?.scrollIntoView({ block: 'nearest' });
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
    const ctx = state.markContext.get(m.ref);
    const el = li([
      piece('time', 'mono', `${fmt(m.startMs, true)}–${fmt(m.endMs, true)}`),
      piece('span', 'what', what),
      piece('span', 'pill', m.boundsSource === 'capture-window' ? `${m.state}, rough` : m.state, m.state),
      markNeedsContext(m) ? piece('span', 'pill flag-context', 'Check context') : null,
      isExternalImportMark(m) ? piece('span', 'pill flag-external', 'external') : null,
      m.fileChanged ? piece('span', 'flag', 'FILE CHANGED, review again') : null,
    ], [], () => select(m.ref));
    el.dataset.ref = m.ref;
    if (state.mark?.ref === m.ref) el.classList.add('selected');
    return el;
  }));
}

// ---------------- actions ----------------

async function loadItem(itemId, keepMark) {
  if (state.itemId !== itemId) {
    resetHubFeedback();
    resetEdgeFinder();
    releaseAudioClip();
    state.markContext.clear();
    $('hubCc0Confirm').checked = false;
    $('importOrigin').value = 'external';
  }
  state.itemId = itemId;
  const here = new URL(location.href);
  if (here.searchParams.get('item') !== itemId) {
    here.searchParams.set('item', itemId);
    history.replaceState(null, '', here);
  }
  const res = await marking(`items/${itemId}`);
  if (state.itemId !== itemId) return;
  if (res.status !== 200) { status(`Cannot open this title (${res.refusal ?? res.status}).`, 'refused'); return; }
  const first = !state.detail || state.detail.item.itemId !== itemId;
  state.detail = res.body;
  if (!feedback && state.me?.mayReview && state.me.hubConfigured) {
    feedback = { itemId, offsetMs: null, boundTarget: null, aligning: false, submitting: false, loading: false };
    $('hubFeedbackPanel').hidden = false;
    void loadHubCandidates(itemId);
    if (section() === 'community') void loadHubSegments(feedback);
  }
  state.fps = res.body.item.frameRate;
  state.clock = res.body.binding?.tracks.find((t) => t.kind === 'video') ?? null;
  if (first) {
    document.body.dataset.ready = '0';
    state.frame = null;
    state.captureRef = null;
    state.videoError = null;
    video.closest('.player')?.classList.remove('unplayable');
    $('videoNote').hidden = true;
    picture.clear();
    player.load(itemId);
    // A file that cannot be played here must not stop the review: marks can still be typed.
    await new Promise((resolve) => {
      const done = () => { video.removeEventListener('loadeddata', done); video.removeEventListener('error', done); resolve(); };
      video.addEventListener('loadeddata', done);
      video.addEventListener('error', done);
    });
    if (state.itemId !== itemId) return;
    if (frameNav()) await showFrame(0);
    document.body.dataset.ready = '1';
    if (state.itemId !== itemId) return;
    if (state.me?.mayMark) void loadSubtitles(itemId);
  }
  else if (frameNav() && state.frame == null) await showFrame(0);
  state.mark = keepMark ? state.detail.marks.find((m) => m.ref === keepMark) ?? null : null;
  ensureItemOption(itemId, res.body.item.name, res.body.captures.length, res.body.marks.length);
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
  stopLoop({ pauseMedia: true });
  // A background refresh reselects the same mark; anything else must not receive this mark's search result.
  if (state.edgeFor !== ref) resetEdgeFinder();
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
  // The end is exclusive: the start of the frame after the last affected one, clamped to the edition duration.
  state.outMs = clampMs(Math.ceil(frameStart(state.frame + 1)));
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
  // Rejecting a mark keeps its revision, so the state this page showed is sent too.
  const body = { rev: m.rev, expectedState: m.state, ...exact };
  const res = await marking(`marks/${encodeURIComponent(m.ref)}`, { method: 'PUT', body });
  if (res.status !== 200) { status(`Not saved: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status(`Proposed rev ${res.body.rev}: ${fmt(res.body.startMs, true)}–${fmt(res.body.endMs, true)}.`, 'proposed');
  await loadItem(state.itemId, m.ref);
}

async function decide(kind, { autoAdvance = true } = {}) {
  const m = state.mark;
  if (state.deciding || !m || $(`${kind}Btn`).disabled) return;
  state.deciding = true;
  try {
    const nextRef = autoAdvance ? nextUnreviewedMark(state.detail?.marks, m.ref) : null;
    const res = await marking(`marks/${encodeURIComponent(m.ref)}/${kind}`, { method: 'POST', body: { rev: m.rev } });
    if (res.status !== 200) { status(`Not ${kind}ed: ${res.refusal ?? res.status}.`, 'refused'); return; }
    status(`${kind === 'accept' ? 'Accepted' : 'Rejected'} rev ${m.rev} (audit #${res.body.seq}).`, `${kind}ed`);
    await loadItem(state.itemId, nextRef ?? m.ref);
    if (nextRef && state.detail?.marks?.some((x) => x.ref === nextRef)) {
      select(nextRef);
      const row = $('marks').querySelector(`li[data-ref="${CSS.escape(nextRef)}"]`);
      row?.scrollIntoView({ block: 'nearest' });
    }
  } finally {
    state.deciding = false;
  }
}

async function publish() {
  const res = await marking(`items/${state.itemId}/publish`, { method: 'POST', body: {} });
  if (res.status !== 200) { status(`Not published: ${res.refusal ?? res.status}.`, 'refused'); return; }
  status(publishMessage(res.body), 'published');
}

function acceptedMarksSplit() {
  if (!state.me?.mayReview || !state.detail?.binding || !state.detail?.marks) return { shareable: [], external: [] };
  const accepted = state.detail.marks.filter((m) => m.state === 'accepted' && !m.fileChanged && m.category && m.action && m.severity != null);
  const shareable = [];
  const external = [];
  for (const m of accepted) {
    if (isExternalImportMark(m)) external.push(m);
    else shareable.push(m);
  }
  return { shareable, external };
}

function updateHubShareActions() {
  const btn = $('shareHubBtn');
  const info = $('hubShareInfo');
  const cc0Wrap = $('hubCc0Wrap');
  const cc0Box = $('hubCc0Confirm');
  const linkWrap = $('hubLinkTitleWrap');
  const linkBox = $('hubLinkTitle');
  const excludedNote = $('hubExcludedNote');
  if (!btn || !info) return;
  const isReviewer = Boolean(state.me?.mayReview);
  btn.hidden = !isReviewer;
  info.hidden = !isReviewer;
  if (cc0Wrap) cc0Wrap.hidden = !isReviewer || !state.me?.hubConfigured;
  const showLinkTitle = Boolean(
    isReviewer &&
    state.me?.hubConfigured &&
    state.hubCandidates?.itemId === state.itemId &&
    state.hubCandidates?.loaded &&
    state.hubCandidates?.catalogSupported &&
    state.hubCandidates?.canPublishTitle
  );
  if (linkWrap) linkWrap.hidden = !showLinkTitle;
  if (linkBox) {
    if (!showLinkTitle) linkBox.checked = false;
    linkBox.disabled = state.hubSharing;
  }
  if (!isReviewer) {
    if (excludedNote) excludedNote.hidden = true;
    return;
  }
  if (!state.me?.hubConfigured) {
    btn.disabled = true;
    if (excludedNote) excludedNote.hidden = true;
    info.textContent = 'Household-only mode (set a Hub API URL in Cleanyfin settings to share).';
    return;
  }
  const { shareable, external } = acceptedMarksSplit();
  if (excludedNote) {
    excludedNote.hidden = external.length === 0;
    if (external.length > 0) {
      excludedNote.textContent = `${external.length} accepted mark${external.length === 1 ? '' : 's'} came from an external import and ${external.length === 1 ? 'is' : 'are'} excluded from Hub sharing (still usable locally and in .mcf / .edl exports).`;
    }
  }
  const count = shareable.length;
  const confirmed = Boolean(cc0Box?.checked);
  btn.disabled = state.hubSharing || !state.itemId || !state.detail?.binding || count === 0 || !confirmed;
  btn.textContent = state.hubSharing
    ? 'Sharing to hub…'
    : count > 0 ? `Share ${count} accepted mark${count === 1 ? '' : 's'} to hub` : 'Share accepted marks to hub';
  info.textContent = state.me?.hubKeyId ? `Signed as ${state.me.hubKeyId}` : 'Signed with your per-user Ed25519 hub key';
}

function shareStatus(text, result = '') {
  $('hubShareStatus').textContent = text;
  $('hubShareStatus').dataset.result = result;
}

async function shareToHub() {
  const itemId = state.itemId;
  const { shareable } = acceptedMarksSplit();
  if (state.hubSharing || !itemId || !state.me?.hubConfigured || shareable.length === 0 || !$('hubCc0Confirm').checked) return;
  // Snapshot the reviewer's opt-in choice before confirmation and network I/O so late catalog responses cannot toggle it.
  const wantsLinkTitle = Boolean(!$('hubLinkTitleWrap')?.hidden && $('hubLinkTitle')?.checked);
  const keyNote = state.me.hubKeyId ? ` under ${state.me.hubKeyId}` : '';
  const title = state.detail?.item?.name ?? 'this title';
  const linkConfirmNote = wantsLinkTitle
    ? ' This will also link this copy\'s public TMDB or IMDb ID under your Hub contributor key ID (visible in public Hub dumps) so other households with a different rip can find these marks.'
    : '';
  if (!window.confirm(
    `Permanently dedicate ${shareable.length} accepted metadata-only mark(s) for "${title}" to the public domain under CC0-1.0 and share them to the configured Cleanyfin hub${keyNote}? ` +
    'Marks already on the hub are skipped automatically; new marks land pending until a hub moderator approves them. Household custom labels and external imports are never sent.' +
    linkConfirmNote)) return;
  state.hubSharing = true;
  updateHubShareActions();
  shareStatus(`Signing and sharing ${shareable.length} mark(s) to hub…`, 'proposed');
  try {
    const res = await marking(`items/${itemId}/share-hub`, { method: 'POST', body: { cc0: true } });
    if (state.itemId !== itemId) return;
    if (res.status !== 200) {
      const ext = res.body?.excludedExternal > 0 ? ` (${res.body.excludedExternal} external import mark(s) excluded)` : '';
      shareStatus(`Could not share to hub: ${res.refusal ?? res.status}${ext}.`, 'refused');
      return;
    }
    const { submitted, alreadyShared, skipped, failed, excludedExternal, stoppedReason, rejectionSummary, keyId } = res.body;
    const reasonText = {
      HubReadOnly: 'the configured hub is a read-only mirror (submit writes to the upstream hub)',
      HubRateLimited: 'hub rate limit reached; wait a minute and click Share again to resume remaining marks',
      PendingQuotaExceeded: 'your signing key reached its pending review limit on the hub; wait for a moderator to approve existing marks before sharing more',
      TakedownBlocked: 'the hub permanently removed that release span and blocked resubmission',
      HubForbidden: 'this contributor key is not permitted to submit to the hub',
      HubUnauthorized: 'hub rejected the request signature or clock skew',
      HubStorageFull: 'hub storage limit reached',
      UpstreamInvalid: 'hub returned an unreadable or unexpected response',
      UpstreamUnavailable: 'hub could not be reached',
      BatchLimitReached: 'batch cap reached; click Share again to send remaining marks',
    }[stoppedReason] ?? stoppedReason;
    const parts = [`Shared ${submitted} mark(s) to hub as ${keyId} (pending moderator approval)`];
    if (alreadyShared > 0) parts.push(`${alreadyShared} already on hub`);
    if (excludedExternal > 0) parts.push(`${excludedExternal} external import mark(s) excluded`);
    if (skipped > 0) parts.push(`${skipped} skipped (outside hub bounds)`);
    if (failed > 0) parts.push(rejectionSummary ? `${failed} failed (${rejectionSummary})` : `${failed} failed`);
    if (reasonText) parts.push(`stopped: ${reasonText}`);
    let titleNote = '';
    if (wantsLinkTitle && (submitted + alreadyShared) > 0) {
      try {
        const linked = await marking(`items/${itemId}/publish-title`, { method: 'POST', body: {} });
        if (state.itemId !== itemId) return;
        if (linked.status === 200) {
          const { submitted: lSub = 0, deduplicated: lDedup = 0, failed: lFail = 0, failedReason } = linked.body ?? {};
          if (lFail > 0) {
            titleNote = ` Linked ${lSub + lDedup} public movie ID(s), though ${lFail} failed (${hubReason({ refusal: failedReason })}).`;
          } else {
            titleNote = lSub > 0
              ? ' Linked public movie ID on the Hub.'
              : ' Public movie ID was already linked on the Hub.';
          }
          $('hubPublishTitleStatus').textContent = titleNote.trim();
        } else {
          titleNote = ` Marks were saved, though linking the public movie ID failed (${hubReason(linked)}).`;
        }
      } catch {
        if (state.itemId !== itemId) return;
        titleNote = ' Marks were saved, though linking the public movie ID could not be completed.';
      }
    }
    if (!failed && !stoppedReason) {
      $('hubCc0Confirm').checked = false;
      if ($('hubLinkTitle')) $('hubLinkTitle').checked = false;
    }
    shareStatus(`${parts.join('; ')}.${titleNote}`, failed > 0 || stoppedReason ? 'refused' : 'published');
  } finally {
    state.hubSharing = false;
    updateHubShareActions();
  }
}

// ---------------- reviewer feedback, loaded only when the reviewer opens the panel ----------------

// Replace this object on every item change so late responses cannot act on a different copy.
let feedback = null;
function resetHubFeedback() {
  feedback = null;
  state.hubCandidates = null;
  state.hubCandidatesLoading = false;
  state.hubCandidatesGen++;
  state.hubLinkTitleTouched = false;
  state.hubPublishingTitle = false;
  $('hubFeedbackPanel').hidden = true;
  $('hubSegmentsList').replaceChildren();
  shareStatus('');
  $('hubCandidatesList').replaceChildren();
  $('hubCandidatesStatus').textContent = '';
  $('hubPublishTitleBox').hidden = true;
  $('hubPublishTitleStatus').textContent = '';
  $('hubPublishTitleBtn').disabled = false;
  $('hubLinkTitleWrap').hidden = true;
  $('hubLinkTitle').checked = false;
  $('hubLocalTrack').replaceChildren();
  $('hubReferenceFile').value = $('hubTargetFingerprint').value = '';
  $('hubLocalTrack').disabled = $('hubTargetFingerprint').disabled = false;
  $('hubReferenceFile').disabled = $('hubSubmitCalibration').disabled = true;
  $('hubSegmentsStatus').textContent = $('hubPreviewStatus').textContent = $('hubCalibrationStatus').textContent = '';
}

function hubReason(res) {
  return ({
    TooFewMatches: 'Too few distinct cues matched across the movie. Check the language and release.',
    EmptySubtitles: 'One file has no readable subtitle cues.',
    AmbiguousOffset: 'Several offsets fit the subtitles, so no calibration was selected.',
    SpeedOrCutMismatch: 'The timing changes across the movie in a way that could not be safely aligned. Check for a reordered cut or incompatible copy.',
    PreviewRequired: 'Measure timing against this reference copy again before submitting.',
    TargetDurationUnknown: 'The Hub needs approved segments with one consistent runtime for the reference fingerprint.',
    NoLocalSubtitles: 'This copy needs a text subtitle track before Jellyfin can auto-align timing.',
    NoTextSubtitles: 'This copy needs a text subtitle track before Jellyfin can compare timing.',
    NoTargetProfanitySegments: 'That Hub copy does not have approved profanity segments yet, so upload a reference subtitle file instead.',
    InvalidSubtitles: 'Jellyfin could not read one of the subtitle files.',
    InvalidPreview: 'Check the selected subtitle track and reference fingerprint before comparing.',
    MoviehashUnavailable: 'Jellyfin could not read a fingerprint for this copy.',
    MissingExternalId: 'This title does not have a TMDB or IMDb ID in Jellyfin yet.',
    UnknownDuration: 'Jellyfin does not know this copy’s runtime yet.',
    InvalidCalibration: 'Use a different copy’s fingerprint in the format osh:0123456789abcdef.',
    LimitExceeded: 'Choose a smaller subtitle file. The upload limit is 2 MiB.',
    HubDoesNotSupportCatalog: 'This Hub does not support release catalog title links yet.',
    HubDoesNotSupportV2Calibration: 'This Hub does not support speed-adjusted or piecewise calibrations yet.',
    TakedownBlocked: 'The Hub permanently removed this release and blocked resubmitting links for it.',
    HubRateLimited: 'The Hub is limiting requests. Try again later.',
    HubReadOnly: 'This Hub does not accept changes.',
    HubForbidden: 'Your Hub key is not permitted to perform this action.',
    HubUnauthorized: 'The Hub rejected the request signature or clock skew.',
    UpstreamUnavailable: 'The Hub could not be reached right now.',
  })[res.refusal] ?? `The request failed (${res.refusal ?? res.status}).`;
}

function hasLocalTextTrack() {
  const sel = $('hubLocalTrack');
  return Boolean(sel && sel.options.length > 0 && sel.value !== '');
}

function formatShiftSeconds(offsetMs) {
  const sec = (offsetMs ?? 0) / 1000;
  const sign = sec > 0 ? '+' : sec < 0 ? '-' : '';
  return `${sign}${Math.abs(sec).toFixed(1)} seconds`;
}

function formatAlignmentSummary(body, isAuto) {
  const intervals = Array.isArray(body?.intervals) ? body.intervals : [];
  const scalePpm = Number.isFinite(body?.scalePpm) ? body.scalePpm : 1_000_000;
  const cues = body?.matchedCues ?? 0;
  const speedDiff = Math.abs(scalePpm - 1_000_000);
  let speedLabel = null;
  if (speedDiff > 100) {
    if (scalePpm >= 958_500 && scalePpm <= 960_500) speedLabel = '25fps speedup';
    else if (scalePpm >= 1_041_000 && scalePpm <= 1_043_500) speedLabel = '25fps slowdown';
    else speedLabel = `${(scalePpm / 1_000_000).toFixed(4)}x speed adjustment`;
  }

  let kind;
  if (intervals.length > 1) {
    kind = speedLabel
      ? `a ${speedLabel} across ${intervals.length} intervals`
      : `${intervals.length} intervals`;
  } else if (speedLabel) {
    kind = `a ${speedLabel}`;
  } else {
    kind = `a constant shift of ${formatShiftSeconds(body?.offsetMs ?? 0)}`;
  }

  const cueUnit = isAuto
    ? (cues === 1 ? 'profanity cue' : 'profanity cues')
    : (cues === 1 ? 'subtitle cue' : 'subtitle cues');

  if (isAuto) {
    const mapped = body?.mappedSegmentCount ?? 0;
    const withheld = body?.withheldSegmentCount ?? 0;
    const mapText = `${mapped} ${mapped === 1 ? 'segment maps' : 'segments map'} cleanly`;
    const withheldText = withheld > 0 ? `, ${withheld} withheld inside a cut gap` : '';
    return `Matched ${kind} across ${cues} ${cueUnit} (${mapText}${withheldText}).`;
  }

  const confPct = Math.round((body?.confidence ?? 0) * 100);
  const spread = body?.spreadMs ?? 0;
  return `Matched ${kind} across ${cues} ${cueUnit} (${confPct}% confidence, ${spread} ms spread).`;
}

function formatDurationDelta(deltaMs) {
  if (deltaMs == null || !Number.isFinite(deltaMs)) return '';
  if (Math.abs(deltaMs) < 1000) return 'same runtime';
  const dir = deltaMs < 0 ? 'shorter' : 'longer';
  const totalSec = Math.round(Math.abs(deltaMs) / 1000);
  if (totalSec < 60) return `${totalSec} second${totalSec === 1 ? '' : 's'} ${dir}`;
  const mins = Math.floor(totalSec / 60);
  const remSec = totalSec % 60;
  if (remSec === 0) return `${mins} minute${mins === 1 ? '' : 's'} ${dir}`;
  return `${mins} min ${remSec} s ${dir}`;
}

function formatCandidateSummary(candidate) {
  const parts = [];
  const delta = formatDurationDelta(candidate.durationDeltaMs);
  if (delta) parts.push(delta);
  const segLabel = `${candidate.segmentCount} segment${candidate.segmentCount === 1 ? '' : 's'}`;
  const catEntries = Object.entries(candidate.categories ?? {})
    .filter(([, n]) => Number.isFinite(n) && n > 0)
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
    .map(([cat, count]) => `${count} ${cat.replaceAll('_', ' ')}`);
  parts.push(catEntries.length ? `${segLabel} (${catEntries.join(', ')})` : segLabel);
  return parts.join(', ');
}

function renderHubCandidates() {
  const data = state.hubCandidates;
  const list = $('hubCandidatesList');
  const message = $('hubCandidatesStatus');
  const publishBox = $('hubPublishTitleBox');
  const publishBtn = $('hubPublishTitleBtn');
  if (!data || data.itemId !== state.itemId) {
    list.replaceChildren();
    publishBox.hidden = true;
    return;
  }
  const activeTarget = $('hubTargetFingerprint').value.trim();
  const candidates = data.candidates ?? [];
  const canAutoAlign = hasLocalTextTrack() && !feedback?.aligning && !feedback?.submitting;
  const busy = Boolean(feedback?.aligning || feedback?.submitting);
  list.replaceChildren(...candidates.map((c) => {
    const row = document.createElement('li');
    row.dataset.fingerprint = c.fingerprint;
    if (activeTarget === c.fingerprint) row.classList.add('selected');
    const meta = document.createElement('div');
    meta.className = 'hub-candidate-meta';
    meta.append(
      piece('span', 'mono', c.fingerprint),
      piece('span', 'what', formatCandidateSummary(c)),
    );
    const actions = document.createElement('div');
    actions.className = 'hub-candidate-actions';
    const autoBtn = document.createElement('button');
    autoBtn.type = 'button';
    autoBtn.className = 'small primary';
    autoBtn.textContent = 'Auto-align';
    autoBtn.disabled = !canAutoAlign;
    autoBtn.title = hasLocalTextTrack()
      ? 'Match this copy using local subtitle profanity timestamps and approved Hub profanity segments'
      : 'This copy needs a text subtitle track before Jellyfin can auto-align timing';
    autoBtn.addEventListener('click', () => void autoAlignCandidate(c.fingerprint));
    const useBtn = document.createElement('button');
    useBtn.type = 'button';
    useBtn.className = 'small';
    useBtn.textContent = 'Use this copy';
    useBtn.disabled = busy;
    useBtn.addEventListener('click', () => {
      const targetInput = $('hubTargetFingerprint');
      const prev = targetInput.value.trim();
      const switchingCopy = prev !== c.fingerprint;
      targetInput.value = c.fingerprint;
      if (feedback && (switchingCopy || (feedback.boundTarget && feedback.boundTarget !== c.fingerprint))) {
        feedback.offsetMs = null;
        feedback.boundTarget = null;
        $('hubReferenceFile').value = '';
        $('hubPreviewStatus').textContent = '';
      }
      updateCalibration();
      for (const el of list.querySelectorAll('li')) {
        el.classList.toggle('selected', el.dataset.fingerprint === c.fingerprint);
      }
      $('hubCalibrationStatus').textContent = feedback?.offsetMs != null
        ? `Selected ${c.fingerprint} as the reference copy. You can submit this calibration to the Hub now.`
        : `Selected ${c.fingerprint} as the reference copy. Click Auto-align or upload its subtitle file below to measure timing.`;
    });
    actions.append(autoBtn, useBtn);
    row.append(meta, actions);
    return row;
  }));

  if (!data.catalogSupported) {
    message.textContent = 'This Hub does not serve a release catalog yet, so other copies cannot be discovered automatically.';
  } else if (candidates.length > 0) {
    message.textContent = `Found ${candidates.length} other ${candidates.length === 1 ? 'copy' : 'copies'} of this movie on the Hub.`;
  } else if (!(data.localExternalIds?.length)) {
    message.textContent = 'This title does not have a TMDB or IMDb ID in Jellyfin yet. Add one in Jellyfin metadata so Jellyfin can look for other copies locally.';
  } else {
    message.textContent = 'No other copies of this movie are listed on the Hub yet.';
  }

  const canLink = Boolean(state.me?.mayReview && state.me?.hubConfigured && data.catalogSupported && data.canPublishTitle);
  publishBox.hidden = !canLink;
  publishBtn.disabled = state.hubPublishingTitle;
  updateHubShareActions();
}

async function loadHubCandidates(itemId) {
  if (!itemId || !state.me?.hubConfigured || state.hubCandidatesLoading) return;
  const gen = ++state.hubCandidatesGen;
  state.hubCandidatesLoading = true;
  $('hubCandidatesStatus').textContent = 'Checking the local Hub catalog for other copies…';
  try {
    const res = await marking(`items/${itemId}/hub-candidates`);
    if (gen !== state.hubCandidatesGen || state.itemId !== itemId) return;
    if (res.status !== 200) {
      state.hubCandidates = { itemId, loaded: false, catalogSupported: false, canPublishTitle: false, localExternalIds: [], candidates: [] };
      $('hubCandidatesList').replaceChildren();
      $('hubPublishTitleBox').hidden = true;
      $('hubCandidatesStatus').textContent = hubReason(res);
      updateHubShareActions();
      return;
    }
    state.hubCandidates = {
      itemId,
      loaded: true,
      catalogSupported: Boolean(res.body?.catalogSupported),
      fingerprint: res.body?.fingerprint ?? '',
      canPublishTitle: Boolean(res.body?.canPublishTitle),
      localExternalIds: Array.isArray(res.body?.localExternalIds) ? res.body.localExternalIds : [],
      candidates: Array.isArray(res.body?.candidates) ? res.body.candidates : [],
    };
    renderHubCandidates();
  } catch {
    if (gen !== state.hubCandidatesGen || state.itemId !== itemId) return;
    state.hubCandidates = { itemId, loaded: false, catalogSupported: false, canPublishTitle: false, localExternalIds: [], candidates: [] };
    $('hubCandidatesList').replaceChildren();
    $('hubPublishTitleBox').hidden = true;
    $('hubCandidatesStatus').textContent = 'Could not check the Hub catalog right now. Open this section again to try again.';
    updateHubShareActions();
  } finally {
    if (gen === state.hubCandidatesGen) state.hubCandidatesLoading = false;
  }
}

async function publishTitleStandalone() {
  const itemId = state.itemId;
  if (!itemId || state.hubPublishingTitle || !state.hubCandidates?.canPublishTitle) return;
  state.hubPublishingTitle = true;
  const btn = $('hubPublishTitleBtn');
  const message = $('hubPublishTitleStatus');
  btn.disabled = true;
  message.textContent = 'Linking public TMDB or IMDb ID on the Hub…';
  try {
    const res = await marking(`items/${itemId}/publish-title`, { method: 'POST', body: {} });
    if (state.itemId !== itemId) return;
    if (res.status !== 200) {
      message.textContent = hubReason(res);
      return;
    }
    const { submitted = 0, deduplicated = 0, failed = 0, failedReason } = res.body ?? {};
    if (failed > 0) {
      message.textContent = `Linked ${submitted + deduplicated} public movie ID(s), though ${failed} failed (${hubReason({ refusal: failedReason })}).`;
    } else if (submitted > 0 && deduplicated > 0) {
      message.textContent = `Linked ${submitted} new public movie ID on the Hub (${deduplicated} already linked).`;
    } else if (submitted > 0) {
      message.textContent = submitted === 1
        ? 'Linked this movie’s public ID on the Hub.'
        : `Linked ${submitted} public movie IDs on the Hub.`;
    } else {
      message.textContent = 'This copy’s public movie ID is already linked on the Hub.';
    }
  } catch {
    if (state.itemId === itemId) message.textContent = 'Could not link the public movie ID on the Hub right now.';
  } finally {
    state.hubPublishingTitle = false;
    if (state.itemId === itemId) btn.disabled = false;
  }
}

async function loadHubSegments(view, vote = null) {
  if (!view || view !== feedback || view.loading) return;
  view.loading = true;
  const message = $('hubSegmentsStatus');
  const list = $('hubSegmentsList');
  for (const button of list.querySelectorAll('button')) button.disabled = true;
  message.textContent = vote ? 'Sending your vote…' : 'Looking up this copy…';
  try {
    if (vote) {
      const sent = await marking(`items/${view.itemId}/hub-vote`, { method: 'POST', body: vote });
      if (view !== feedback) return;
      if (sent.status !== 200) { message.textContent = hubReason(sent); return; }
    }
    const res = await marking(`items/${view.itemId}/hub-segments`);
    if (view !== feedback) return;
    if (res.status !== 200) { message.textContent = hubReason(res); return; }
    const segments = res.body.segments;
    list.replaceChildren(...segments.map((s) => {
      const details = [`${fmt(s.startMs, true)} to ${fmt(s.endMs, true)}`, s.category.replaceAll('_', ' '), s.action, `score ${s.votes}`];
      if (s.endorsedBy.length) details.push(`endorsed by ${s.endorsedBy.join(', ')}`);
      if (s.curatorLocked) details.push('locked by a curator');
      const send = (value) => loadHubSegments(view, { segmentId: s.id, vote: value });
      return li([details.join(', ')], [['Helpful (+1)', () => send(1)], ['Wrong (-1)', () => send(-1), 'ghost']]);
    }));
    message.textContent = segments.length ? (vote ? 'The Hub recorded your vote.' : '') : 'No approved segments match this copy.';
  } catch {
    if (view === feedback) message.textContent = 'Could not check the Hub. Open this section again to refresh.';
  } finally {
    view.loading = false;
    if (view === feedback) for (const button of list.querySelectorAll('button')) button.disabled = false;
  }
}

function updateCalibration() {
  const target = $('hubTargetFingerprint').value.trim();
  const validTarget = /^osh:[0-9a-f]{16}$/.test(target);
  const targetMismatch = Boolean(feedback?.boundTarget && feedback.boundTarget !== target);
  $('hubSubmitCalibration').disabled = feedback?.offsetMs == null || feedback.submitting || feedback.aligning ||
    !validTarget || targetMismatch;
}

async function autoAlignCandidate(targetFingerprint) {
  const view = feedback;
  if (!view || view.aligning || view.submitting || !hasLocalTextTrack()) return;
  view.aligning = true;
  view.offsetMs = null;
  view.boundTarget = null;
  $('hubTargetFingerprint').value = targetFingerprint;
  $('hubReferenceFile').value = '';
  const message = $('hubPreviewStatus');
  $('hubCalibrationStatus').textContent = '';
  $('hubLocalTrack').disabled = $('hubReferenceFile').disabled = $('hubTargetFingerprint').disabled = true;
  updateCalibration();
  renderHubCandidates();
  message.textContent = 'Auto-aligning local subtitle cues against approved Hub profanity segments…';
  try {
    const body = { targetFingerprint, streamIndex: Number($('hubLocalTrack').value) };
    const res = await marking(`items/${view.itemId}/hub-align-auto`, { method: 'POST', body });
    if (view !== feedback) return;
    if (res.status !== 200) {
      message.textContent = hubReason(res);
      return;
    }
    view.offsetMs = res.body.offsetMs;
    view.boundTarget = res.body.targetFingerprint ?? targetFingerprint;
    message.textContent = formatAlignmentSummary(res.body, true);
    $('hubCalibrationStatus').textContent = `Ready to submit this calibration for ${view.boundTarget} to the Hub.`;
  } catch {
    if (view === feedback) message.textContent = 'Jellyfin could not auto-align this copy right now.';
  } finally {
    if (view === feedback) {
      view.aligning = false;
      $('hubLocalTrack').disabled = $('hubTargetFingerprint').disabled = false;
      $('hubReferenceFile').disabled = !hasLocalTextTrack();
      updateCalibration();
      renderHubCandidates();
    }
  }
}

async function previewCalibration() {
  const view = feedback;
  if (!view || view.aligning || view.submitting) return;
  view.offsetMs = null;
  view.boundTarget = null;
  updateCalibration();
  const file = $('hubReferenceFile').files[0];
  const message = $('hubPreviewStatus');
  $('hubCalibrationStatus').textContent = message.textContent = '';
  if (!file) return;
  if (file.size > 2 * 1024 * 1024) { message.textContent = hubReason({ refusal: 'LimitExceeded' }); return; }
  $('hubLocalTrack').disabled = $('hubReferenceFile').disabled = true;
  message.textContent = 'Comparing subtitles on Jellyfin…';
  try {
    const body = { streamIndex: Number($('hubLocalTrack').value), referenceSubtitleText: await file.text() };
    const selectedTarget = $('hubTargetFingerprint').value.trim();
    if (/^osh:[0-9a-f]{16}$/.test(selectedTarget)) body.targetFingerprint = selectedTarget;
    if (view !== feedback) return;
    const res = await marking(`items/${view.itemId}/hub-calibrate-preview`, { method: 'POST', body });
    if (view !== feedback) return;
    if (res.status !== 200) { message.textContent = hubReason(res); return; }
    view.offsetMs = res.body.offsetMs;
    view.boundTarget = body.targetFingerprint ?? null;
    message.textContent = formatAlignmentSummary(res.body, false);
  } catch {
    if (view === feedback) message.textContent = 'Jellyfin could not compare these subtitles.';
  } finally {
    if (view === feedback) {
      $('hubLocalTrack').disabled = false;
      $('hubReferenceFile').disabled = !hasLocalTextTrack();
      updateCalibration();
    }
  }
}

async function submitCalibration() {
  const view = feedback;
  if (!view || $('hubSubmitCalibration').disabled) return;
  const body = { targetFingerprint: $('hubTargetFingerprint').value.trim(), offsetMs: view.offsetMs };
  const message = $('hubCalibrationStatus');
  view.submitting = true;
  updateCalibration();
  renderHubCandidates();
  $('hubLocalTrack').disabled = $('hubReferenceFile').disabled = $('hubTargetFingerprint').disabled = true;
  message.textContent = 'Submitting timing to the Hub…';
  try {
    const res = await marking(`items/${view.itemId}/hub-calibrate`, { method: 'POST', body });
    if (view !== feedback) return;
    if (res.status !== 200) { message.textContent = hubReason(res); return; }
    view.offsetMs = null;
    view.boundTarget = null;
    message.textContent = 'The Hub received the calibration for review.';
  } catch {
    if (view === feedback) message.textContent = 'Could not confirm whether the Hub received the calibration.';
  } finally {
    if (view === feedback) {
      view.submitting = false;
      $('hubLocalTrack').disabled = $('hubTargetFingerprint').disabled = false;
      $('hubReferenceFile').disabled = !hasLocalTextTrack();
      updateCalibration();
      renderHubCandidates();
    }
  }
}

/** Community data is looked up only when the reviewer opens that section. */
function openCommunity() {
  updateCommunityNote();
  if (!feedback) return;
  if (!$('hubSegmentsList').children.length) void loadHubSegments(feedback);
  if (feedback && (!state.hubCandidates?.loaded || state.hubCandidates.itemId !== feedback.itemId)) {
    void loadHubCandidates(feedback.itemId);
  }
}

function updateCommunityNote() {
  const note = $('communityNote');
  note.textContent = !state.me?.mayReview ? 'Only a household reviewer can share marks or vote.'
    : !state.me.hubConfigured ? 'No community Hub is set up. Add a Hub address in the Cleanyfin plugin settings to share marks or see what others marked.'
      : !state.itemId ? 'Choose a title above to see what others marked and to share your own.' : '';
  note.hidden = !note.textContent;
  $('sharePanel').hidden = !state.me?.mayReview || !state.me.hubConfigured || !state.itemId;
}

$('hubPublishTitleBtn').addEventListener('click', () => void publishTitleStandalone());
$('hubLinkTitle').addEventListener('change', () => { state.hubLinkTitleTouched = true; });
$('hubReferenceFile').addEventListener('change', previewCalibration);
$('hubLocalTrack').addEventListener('change', () => {
  if ($('hubReferenceFile').files[0]) {
    void previewCalibration();
  } else if (feedback) {
    feedback.offsetMs = null;
    feedback.boundTarget = null;
    $('hubPreviewStatus').textContent = '';
    $('hubCalibrationStatus').textContent = '';
    updateCalibration();
  }
});
$('hubTargetFingerprint').addEventListener('input', () => {
  const active = $('hubTargetFingerprint').value.trim();
  if (feedback?.boundTarget && active !== feedback.boundTarget) {
    feedback.offsetMs = null;
    feedback.boundTarget = null;
    $('hubPreviewStatus').textContent = '';
    $('hubCalibrationStatus').textContent = 'Target copy changed. Click Auto-align or upload reference subtitles again.';
  }
  updateCalibration();
  for (const el of $('hubCandidatesList').querySelectorAll('li')) {
    el.classList.toggle('selected', el.dataset.fingerprint === active);
  }
});
$('hubSubmitCalibration').addEventListener('click', submitCalibration);

// ---------------- library search, subtitle profanity scan & batch accept ----------------

function ensureItemOption(itemId, name, captures, marks) {
  const sel = $('itemSelect');
  const label = `${name} (${captures} captures, ${marks} marks)`;
  const existing = [...sel.options].find((o) => o.value === itemId);
  if (existing) { existing.textContent = label; }
  else { sel.append(new Option(label, itemId)); }
  sel.value = itemId;
}

async function searchLibrary(query) {
  const q = (query ?? '').trim();
  const gen = ++state.libGen;
  $('libraryStatus').textContent = 'Searching library…';
  const res = await marking(`library?q=${encodeURIComponent(q)}&limit=20`);
  if (gen !== state.libGen) return;
  if (res.status !== 200) {
    $('libraryStatus').textContent = `Could not search library (${res.refusal ?? res.status}).`;
    $('libraryResults').replaceChildren();
    return;
  }
  const items = res.body?.items ?? [];
  $('libraryStatus').textContent = items.length ? '' : (q ? `No movies or episodes matching "${q}".` : 'No titles found.');
  $('libraryResults').replaceChildren(...items.map((it) => {
    const title = it.seriesName
      ? `${it.seriesName} S${String(it.season ?? 0).padStart(2, '0')}E${String(it.episode ?? 0).padStart(2, '0')}: ${it.name}`
      : `${it.name}${it.year ? ` (${it.year})` : ''}`;
    return li([
      piece('span', '', title),
      it.hasTextSubtitles ? piece('span', 'pill', 'subtitles', 'accepted') : null,
    ], [], () => {
      $('librarySearch').value = '';
      $('libraryResults').replaceChildren();
      void loadItem(it.itemId);
    });
  }));
}

async function loadSubtitles(itemId) {
  state.subTracks = [];
  state.subSuggestions = [];
  state.subChecked.clear();
  state.subUploadText = null;
  state.subItemId = null;
  state.importFormat = null;
  state.importEntries = [];
  state.importChecked.clear();
  state.importItemId = null;
  $('subPanel').hidden = !state.me?.mayMark;
  $('interopPanel').hidden = !state.me?.mayMark;
  $('importResults').hidden = true;
  $('interopStatus').textContent = '';
  $('importList').replaceChildren();
  $('subResults').hidden = true;
  $('subStatus').textContent = '';
  $('subList').replaceChildren();
  const res = await marking(`items/${itemId}/subtitles`);
  if (state.itemId !== itemId) return;
  const tracks = res.status === 200 ? (res.body?.tracks ?? []) : [];
  state.subTracks = tracks;
  const sel = $('subTrack');
  const textTracks = tracks.filter((t) => t.isText);
  if (feedback?.itemId === itemId) {
    $('hubLocalTrack').replaceChildren(...textTracks.map((t) => new Option(t.displayTitle, String(t.index), false, t.isDefault)));
    $('hubReferenceFile').disabled = !textTracks.length;
    if (!textTracks.length) $('hubPreviewStatus').textContent = 'This copy needs a text subtitle track to compare timing.';
    renderHubCandidates();
  }
  if (!tracks.length) {
    sel.replaceChildren(new Option('No subtitle tracks on this file (load .srt / .vtt below)', ''));
    $('subSummaryCount').textContent = 'load .srt / .vtt';
  } else {
    sel.replaceChildren(...tracks.map((t) => {
      const suffix = !t.isText ? ' (image track, load .srt/.vtt)' : t.isExternal ? ' (external)' : '';
      const opt = new Option(`${t.displayTitle}${suffix}`, String(t.index));
      opt.disabled = !t.isText;
      return opt;
    }));
    const preferred = textTracks.find((t) => /^en/i.test(t.language) && t.isDefault)
      ?? textTracks.find((t) => /^en/i.test(t.language))
      ?? textTracks[0];
    if (preferred) sel.value = String(preferred.index);
    else sel.selectedIndex = -1;
    $('subSummaryCount').textContent = textTracks.length
      ? `${textTracks.length} text track${textTracks.length === 1 ? '' : 's'}`
      : 'image tracks only';
  }
  updateSubtitleActions();
}

function updateSubtitleActions() {
  const hasTrack = Boolean($('subTrack')?.value);
  if ($('subScanBtn')) $('subScanBtn').disabled = !state.itemId || !hasTrack;
  const count = state.subChecked.size;
  const btn = $('subAddBtn');
  if (!btn) return;
  const bound = Boolean(state.detail?.binding) && state.subItemId === state.itemId;
  btn.textContent = count > 0 ? `Add ${count} proposed mark${count === 1 ? '' : 's'}` : 'Add proposed marks';
  btn.disabled = !bound || count === 0 || !state.me?.mayMark;
}

const SEV_LABEL = { 1: 'mild', 2: 'strong', 3: 'extreme' };

function renderSubtitleSuggestions() {
  const list = $('subList');
  const sugs = state.subSuggestions;
  $('subResults').hidden = sugs.length === 0;
  list.replaceChildren(...sugs.map((s, idx) => {
    const row = document.createElement('li');
    if (s.alreadyCovered) row.classList.add('covered');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.checked = state.subChecked.has(idx);
    cb.setAttribute('aria-label', `Include ${fmt(s.startMs, true)} to ${fmt(s.endMs, true)}`);
    cb.addEventListener('change', () => {
      if (cb.checked) state.subChecked.add(idx); else state.subChecked.delete(idx);
      updateSubtitleActions();
    });
    const meta = document.createElement('div');
    meta.className = 'sub-meta';
    meta.append(piece('time', '', `${fmt(s.startMs, true)}–${fmt(s.endMs, true)}`));
    const sev = piece('span', 'pill', SEV_LABEL[s.severity] ?? `sev ${s.severity}`);
    sev.dataset.sev = String(s.severity);
    meta.append(sev);
    for (const term of s.matchedTerms ?? []) meta.append(piece('span', 'sub-term', term));
    if (needsContextCheck(s.flags)) meta.append(piece('span', 'pill flag-context', contextCheckLabel(s.flags)));
    if (s.alreadyCovered) meta.append(piece('span', 'pill', 'already marked', 'accepted'));
    row.append(cb, meta);
    const rowActions = document.createElement('div');
    rowActions.className = 'sub-pick-actions';
    if (!state.videoError && state.detail?.binding) {
      const jump = document.createElement('button');
      jump.type = 'button';
      jump.className = 'small ghost';
      jump.textContent = 'Jump';
      jump.addEventListener('click', () => seekMs(s.startMs));
      rowActions.append(jump);
    }
    const audition = document.createElement('button');
    audition.type = 'button';
    audition.className = 'small ghost';
    audition.textContent = 'Audition';
    audition.addEventListener('click', () => void auditionSpan(s.startMs, s.endMs, { toggle: false }));
    rowActions.append(audition);
    row.append(rowActions);
    row.append(piece('p', 'sub-quote', s.previewText));
    return row;
  }));
  updateSubtitleActions();
}

async function runSubtitleScan(uploadText = null) {
  const itemId = state.itemId;
  if (!itemId) return;
  const minSeverity = Number($('subSeverity').value);
  const padMs = Number($('subPad').value);
  const body = uploadText != null
    ? { subtitleText: uploadText, minSeverity, padMs }
    : { streamIndex: Number($('subTrack').value), minSeverity, padMs };
  if (uploadText == null && !Number.isFinite(body.streamIndex)) return;
  $('subStatus').textContent = 'Scanning subtitles…';
  $('subScanBtn').disabled = true;
  try {
    const res = await marking(`items/${itemId}/subtitle-scan`, { method: 'POST', body });
    if (state.itemId !== itemId) return;
    if (res.status !== 200) {
      $('subStatus').textContent = `Subtitle scan failed: ${res.refusal ?? res.status}.`;
      state.subSuggestions = [];
      state.subChecked.clear();
      state.subItemId = null;
      renderSubtitleSuggestions();
      return;
    }
    const { cueCount, matchCount, suggestions } = res.body;
    state.subItemId = itemId;
    state.subSuggestions = suggestions ?? [];
    state.subChecked = new Set();
    let flaggedCount = 0;
    state.subSuggestions.forEach((s, i) => {
      if (needsContextCheck(s.flags)) {
        if (!s.alreadyCovered) flaggedCount++;
        return;
      }
      if (!s.alreadyCovered) state.subChecked.add(i);
    });
    const fresh = state.subChecked.size;
    const flaggedNote = flaggedCount > 0 ? `, ${flaggedCount} flagged to check context` : '';
    $('subStatus').textContent = matchCount === 0
      ? `Scanned ${cueCount} cues: no profanity matches at this severity.`
      : `Scanned ${cueCount} cues: ${matchCount} match${matchCount === 1 ? '' : 'es'} (${fresh} selected${flaggedNote}).${!state.detail?.binding ? ' Waiting for file verification before adding marks.' : ''}`;
    renderSubtitleSuggestions();
  } finally {
    if (state.itemId === itemId) updateSubtitleActions();
  }
}

async function addSubtitleMarks() {
  const itemId = state.itemId;
  if (!itemId || state.subItemId !== itemId || !state.detail?.binding || state.subChecked.size === 0) return;
  const action = $('subAction').value;
  const indices = [...state.subChecked].sort((a, b) => a - b);
  const marks = indices.map((idx) => {
    const s = state.subSuggestions[idx];
    const entry = { startMs: s.startMs, endMs: s.endMs, category: 'profanity', severity: s.severity, action };
    if (Array.isArray(s.flags) && s.flags.length > 0) entry.flags = s.flags;
    return entry;
  });
  $('subAddBtn').disabled = true;
  $('subStatus').textContent = `Adding ${marks.length} proposed mark${marks.length === 1 ? '' : 's'}…`;
  let added = 0;
  let firstRef = null;
  for (let i = 0; i < marks.length; i += 250) {
    const chunk = marks.slice(i, i + 250);
    const chunkIdx = indices.slice(i, i + 250);
    const res = await marking(`items/${itemId}/subtitle-marks`, { method: 'POST', body: { marks: chunk } });
    if (state.itemId !== itemId) return;
    if (res.status !== 201) {
      $('subStatus').textContent = `Could not add marks: ${res.refusal ?? res.status}.`;
      renderSubtitleSuggestions();
      return;
    }
    added += res.body.count;
    const createdMarks = res.body.marks ?? [];
    firstRef ??= createdMarks[0]?.ref ?? null;
    chunkIdx.forEach((idx, offset) => {
      const sug = state.subSuggestions[idx];
      const created = createdMarks[offset];
      if (created?.ref && sug) {
        state.markContext.set(created.ref, {
          previewText: sug.previewText ?? '',
          matchedTerms: Array.isArray(sug.matchedTerms) ? sug.matchedTerms : [],
          flags: Array.isArray(sug.flags) ? sug.flags : [],
        });
      }
      sug.alreadyCovered = true;
      state.subChecked.delete(idx);
    });
  }
  renderSubtitleSuggestions();
  $('subStatus').textContent = `Added ${added} proposed mark${added === 1 ? '' : 's'}. Review or accept them, then Publish.`;
  status(`Added ${added} proposed mark${added === 1 ? '' : 's'} from subtitles.`, 'proposed');
  await loadItem(itemId, firstRef);
}

function markNeedsContext(m) {
  if (needsContextCheck(m?.provenance?.flags)) return true;
  const ctx = state.markContext.get(m.ref);
  return Boolean(ctx && needsContextCheck(ctx.flags));
}

function eligibleBatchMarks() {
  if (!state.me?.mayReview || !state.detail?.marks) return [];
  return state.detail.marks.filter((m) =>
    m.state === 'proposed' && !m.fileChanged && m.boundsSource === 'reviewer' &&
    m.category && m.action && m.severity != null && !markNeedsContext(m) &&
    (state.me.selfApproval || (m.provenance?.by !== state.me.user && m.editedBy !== state.me.user)));
}

function updateAcceptAllButton() {
  const btn = $('acceptAllBtn');
  if (!btn) return;
  const eligible = eligibleBatchMarks();
  btn.hidden = eligible.length < 2;
  btn.textContent = `Accept ${eligible.length} proposed marks`;
  btn.disabled = false;
}

async function acceptAllProposed() {
  const itemId = state.itemId;
  const eligible = eligibleBatchMarks();
  if (!itemId || eligible.length === 0) return;
  if (!window.confirm(`Accept all ${eligible.length} proposed marks on "${state.detail?.item?.name ?? 'this title'}"?`)) return;
  $('acceptAllBtn').disabled = true;
  let accepted = 0;
  let failed = 0;
  for (let i = 0; i < eligible.length; i += 250) {
    const chunk = eligible.slice(i, i + 250).map((m) => ({ ref: m.ref, rev: m.rev }));
    const res = await marking(`items/${itemId}/accept-proposed`, { method: 'POST', body: { marks: chunk } });
    if (state.itemId !== itemId) return;
    if (res.status !== 200) {
      status(`Not accepted: ${res.refusal ?? res.status}.`, 'refused');
      updateAcceptAllButton();
      return;
    }
    accepted += res.body.accepted ?? 0;
    failed += res.body.failed ?? 0;
  }
  status(failed > 0
    ? `Accepted ${accepted} mark(s); ${failed} could not be accepted.`
    : `Accepted ${accepted} proposed mark(s). Click Publish accepted marks to update TV skips.`, 'accepted');
  await loadItem(itemId, state.mark?.ref);
}

// ---------------- MCF / EDL import and export ----------------

function updateInteropActions() {
  const ready = Boolean(state.itemId && state.me?.mayMark);
  const marks = state.detail?.marks ?? [];
  const exportable = marks.some((m) => (m.state === 'accepted' || m.state === 'proposed') && m.category && m.action);
  if ($('exportMcfBtn')) $('exportMcfBtn').disabled = !ready || !exportable;
  if ($('exportEdlBtn')) $('exportEdlBtn').disabled = !ready || !exportable;
  const btn = $('importAddBtn');
  if (!btn) return;
  const count = state.importChecked.size;
  btn.textContent = count > 0 ? `Add ${count} imported mark${count === 1 ? '' : 's'}` : 'Add imported marks';
  btn.disabled = !state.detail?.binding || state.importItemId !== state.itemId || count === 0 || !state.me?.mayMark;
}

function renderImportEntries() {
  const entries = state.importEntries;
  $('importResults').hidden = entries.length === 0;
  $('importList').replaceChildren(...entries.map((e, idx) => {
    const row = document.createElement('li');
    if (e.alreadyCovered) row.classList.add('covered');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.checked = state.importChecked.has(idx);
    cb.setAttribute('aria-label', `Import ${fmt(e.startMs, true)} to ${fmt(e.endMs, true)}`);
    cb.addEventListener('change', () => {
      if (cb.checked) state.importChecked.add(idx); else state.importChecked.delete(idx);
      updateInteropActions();
    });
    const meta = document.createElement('div');
    meta.className = 'sub-meta';
    meta.append(piece('time', '', `${fmt(e.startMs, true)}–${fmt(e.endMs, true)}`));
    const sev = piece('span', 'pill', SEV_LABEL[e.severity] ?? `sev ${e.severity}`);
    sev.dataset.sev = String(e.severity);
    meta.append(sev, piece('span', 'sub-term', `${e.category}, ${e.action}`));
    if (e.alreadyCovered) meta.append(piece('span', 'pill', 'already marked', 'accepted'));
    row.append(cb, meta, piece('p', 'sub-quote', e.rawLabel));
    return row;
  }));
  updateInteropActions();
}

async function previewImportFile(file) {
  const itemId = state.itemId;
  if (!itemId) return;
  if (file.size > 1024 * 1024) { $('interopStatus').textContent = 'Filter file is larger than 1 MB.'; return; }
  const lower = (file.name || '').toLowerCase();
  const format = lower.endsWith('.mcf') || lower.endsWith('.vtt') ? 'mcf' : lower.endsWith('.edl') ? 'edl' : 'auto';
  const content = await file.text();
  if (state.itemId !== itemId) return;
  $('interopStatus').textContent = 'Reading filter file…';
  const res = await marking(`items/${itemId}/import-preview`, { method: 'POST', body: { content, format } });
  if (state.itemId !== itemId) return;
  if (res.status !== 200) {
    $('interopStatus').textContent = `Could not read filter file: ${res.refusal ?? res.status}.`;
    state.importEntries = [];
    state.importChecked.clear();
    state.importItemId = null;
    renderImportEntries();
    return;
  }
  state.importItemId = itemId;
  state.importFormat = res.body.format;
  state.importEntries = res.body.entries ?? [];
  $('importOrigin').value = 'external';
  state.importChecked = new Set();
  state.importEntries.forEach((e, i) => { if (!e.alreadyCovered) state.importChecked.add(i); });
  const fresh = state.importChecked.size;
  const skipped = res.body.skippedLines > 0 ? ` (${res.body.skippedLines} skipped)` : '';
  $('interopStatus').textContent = state.importEntries.length === 0
    ? `No valid ${res.body.format.toUpperCase()} entries found${skipped}.`
    : `Parsed ${state.importEntries.length} ${res.body.format.toUpperCase()} entr${state.importEntries.length === 1 ? 'y' : 'ies'} (${fresh} new)${skipped}.`;
  renderImportEntries();
}

async function addImportedMarks() {
  const itemId = state.itemId;
  if (!itemId || state.importItemId !== itemId || !state.detail?.binding || state.importChecked.size === 0 || !state.importFormat) return;
  const indices = [...state.importChecked].sort((a, b) => a - b);
  const marks = indices.map((idx) => {
    const e = state.importEntries[idx];
    const m = { startMs: e.startMs, endMs: e.endMs, category: e.category, severity: e.severity, action: e.action };
    if (e.subcategory) m.subcategory = e.subcategory;
    return m;
  });
  $('importAddBtn').disabled = true;
  $('interopStatus').textContent = `Adding ${marks.length} imported mark${marks.length === 1 ? '' : 's'}…`;
  const origin = $('importOrigin').value === 'self' ? 'self' : 'external';
  let added = 0;
  let firstRef = null;
  for (let i = 0; i < marks.length; i += 250) {
    const chunk = marks.slice(i, i + 250);
    const chunkIdx = indices.slice(i, i + 250);
    const res = await marking(`items/${itemId}/import-marks`, { method: 'POST', body: { format: state.importFormat, origin, marks: chunk } });
    if (state.itemId !== itemId) return;
    if (res.status !== 201) {
      $('interopStatus').textContent = `Import refused: ${res.refusal ?? res.status}.`;
      renderImportEntries();
      return;
    }
    added += res.body.count;
    firstRef ??= res.body.marks?.[0]?.ref ?? null;
    for (const idx of chunkIdx) {
      state.importEntries[idx].alreadyCovered = true;
      state.importChecked.delete(idx);
    }
  }
  renderImportEntries();
  $('interopStatus').textContent = `Added ${added} proposed mark${added === 1 ? '' : 's'} from ${state.importFormat.toUpperCase()}.`;
  status(`Imported ${added} proposed mark${added === 1 ? '' : 's'}.`, 'proposed');
  await loadItem(itemId, firstRef);
}

async function exportFilter(format) {
  const itemId = state.itemId;
  if (!itemId) return;
  const hasAccepted = (state.detail?.marks ?? []).some((m) => m.state === 'accepted' && m.category && m.action);
  const scope = hasAccepted ? 'accepted' : 'all';
  $('interopStatus').textContent = `Exporting ${scope} marks as .${format}…`;
  const res = await marking(`items/${itemId}/export?format=${encodeURIComponent(format)}&scope=${scope}`);
  if (state.itemId !== itemId) return;
  if (res.status !== 200) {
    $('interopStatus').textContent = `Export failed (${res.refusal ?? `HTTP ${res.status}`}).`;
    return;
  }
  const base = (state.detail?.item?.name ?? itemId).replace(/[^A-Za-z0-9_-]+/g, '_').replace(/^_+|_+$/g, '') || itemId;
  const blob = new Blob([res.text ?? ''], { type: format === 'mcf' ? 'text/vtt;charset=utf-8' : 'text/plain;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `${base}.${format}`;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  $('interopStatus').textContent = `Downloaded ${base}.${format} (${scope} marks).`;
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
$('category').addEventListener('change', () => { clearEdgeConfirm(); updateEdgeFinderControls(); });
$('playBtn').addEventListener('click', () => {
  if (state.loopMode === 'audio' || (state.videoError && state.audioObjectUrl)) {
    if (audioPreview.paused) audioPreview.play().catch(() => {});
    else audioPreview.pause();
    return;
  }
  if (video.paused) video.play().catch(() => {});
  else video.pause();
});
$('auditionBtn').addEventListener('click', () => auditionClip({ toggle: true }));
$('soundBtn').addEventListener('click', toggleSound);
$('previewMuteBtn').addEventListener('click', togglePreviewMute);
$('prevMarkBtn').addEventListener('click', () => stepQueue(-1));
$('nextMarkBtn').addEventListener('click', () => stepQueue(1));
$('hubCc0Confirm').addEventListener('change', updateHubShareActions);
$('goForm').addEventListener('submit', (e) => { e.preventDefault(); void goTo($('goTo').value); $('goTo').blur(); });
$('setIn').addEventListener('click', setIn);
$('setOut').addEventListener('click', setOut);
$('proposeBtn').addEventListener('click', () => void propose());
$('acceptBtn').addEventListener('click', () => void decide('accept', { autoAdvance: true }));
$('rejectBtn').addEventListener('click', () => void decide('reject', { autoAdvance: true }));
$('publishBtn').addEventListener('click', () => void publish());
$('shareHubBtn').addEventListener('click', () => void shareToHub());
$('acceptAllBtn').addEventListener('click', () => void acceptAllProposed());
$('subScanBtn').addEventListener('click', () => { state.subUploadText = null; void runSubtitleScan(); });
$('subFile').addEventListener('change', async (e) => {
  const file = e.currentTarget.files?.[0];
  e.currentTarget.value = '';
  if (!file) return;
  if (file.size > 2 * 1024 * 1024) { $('subStatus').textContent = 'Subtitle file is larger than 2 MB.'; return; }
  state.subUploadText = await file.text();
  void runSubtitleScan(state.subUploadText);
});
for (const id of ['subSeverity', 'subPad']) {
  $(id).addEventListener('change', () => {
    if (state.subSuggestions.length || state.subUploadText != null) void runSubtitleScan(state.subUploadText);
  });
}
$('subSelectNew').addEventListener('click', () => {
  state.subChecked = new Set();
  state.subSuggestions.forEach((s, i) => {
    if (!s.alreadyCovered && !needsContextCheck(s.flags)) state.subChecked.add(i);
  });
  renderSubtitleSuggestions();
});
$('subSelectNone').addEventListener('click', () => { state.subChecked.clear(); renderSubtitleSuggestions(); });
$('subAddBtn').addEventListener('click', () => void addSubtitleMarks());
$('importFile').addEventListener('change', (e) => {
  const file = e.currentTarget.files?.[0];
  e.currentTarget.value = '';
  if (file) void previewImportFile(file);
});
$('importSelectNew').addEventListener('click', () => {
  state.importChecked = new Set();
  state.importEntries.forEach((e, i) => { if (!e.alreadyCovered) state.importChecked.add(i); });
  renderImportEntries();
});
$('importSelectNone').addEventListener('click', () => { state.importChecked.clear(); renderImportEntries(); });
$('importAddBtn').addEventListener('click', () => void addImportedMarks());
$('exportMcfBtn').addEventListener('click', () => void exportFilter('mcf'));
$('exportEdlBtn').addEventListener('click', () => void exportFilter('edl'));
$('librarySearch').addEventListener('input', (e) => {
  clearTimeout(state.libTimer);
  const q = e.currentTarget.value;
  if (!q.trim()) { state.libGen++; $('libraryStatus').textContent = ''; $('libraryResults').replaceChildren(); return; }
  state.libTimer = setTimeout(() => void searchLibrary(q), 220);
});
$('itemSelect').addEventListener('change', (e) => { if (e.target.value) void loadItem(e.target.value); });
$('signOutBtn').addEventListener('click', async () => { await signOut(); location.reload(); });
video.addEventListener('play', () => {
  $('playBtn').textContent = 'Pause';
  if (!audioPreview.paused) audioPreview.pause();
  ensureMuteTick();
});
video.addEventListener('pause', () => {
  $('playBtn').textContent = 'Play';
  applyAudioMuteState();
});
audioPreview.addEventListener('play', () => {
  if (!video.paused) video.pause();
  ensureMuteTick();
});
audioPreview.addEventListener('pause', () => {
  applyAudioMuteState();
});
audioPreview.addEventListener('ended', () => {
  if (state.looping && state.loopMode === 'audio') {
    audioPreview.currentTime = 0;
    audioPreview.play().catch(() => {});
  } else {
    applyAudioMuteState();
  }
});
// Standard timing reads the playback clock, so keep the readout current while it plays or seeks.
for (const ev of ['timeupdate', 'seeked']) video.addEventListener(ev, () => {
  applyAudioMuteState();
  if (state.detail && !frameNav()) render();
});
video.addEventListener('loadeddata', () => { video.closest('.player')?.classList.remove('unplayable'); });
video.addEventListener('error', () => {
  const code = video.error?.code;
  state.videoError = code === 4 ? 'format not supported' : code === 3 ? 'decode error' : code === 2 ? 'network error' : 'cannot play';
  picture.clear();
  video.closest('.player')?.classList.add('unplayable');
  const note = $('videoNote');
  note.textContent = `Direct preview is not playable in this browser (${state.videoError}; files such as MKV, HEVC or AC-3 often are not). ` +
    'Click Audition clip (L) to play a bounded server audio preview around any mark, or type start and end times.';
  note.hidden = false;
  if (state.detail) render();
});
// While playing, follow the presented frame; stepping resumes from wherever it stopped.
function follow(_, meta) {
  if (!video.paused && frameNav()) { state.frame = Math.round((sourceMs(meta.mediaTime) * state.fps) / 1000); render(); }
  video.requestVideoFrameCallback(follow);
}
if (HAS_FRAME_CALLBACK) video.requestVideoFrameCallback(follow);

// ---------------- sections: one at a time, linked by hash ----------------

const SECTIONS = ['editor', 'subtitles', 'files', 'community', 'settings'];
const section = () => { const s = location.hash.slice(1); return SECTIONS.includes(s) ? s : 'editor'; };

function showSection() {
  const now = section();
  document.body.dataset.section = now;
  $('titleBar').hidden = now === 'settings' || !session();
  for (const el of document.querySelectorAll('.review > [data-section]')) el.hidden = !el.dataset.section.split(' ').includes(now);
  for (const a of $('sections').querySelectorAll('a')) {
    if (a.hash === `#${now}`) a.setAttribute('aria-current', 'true'); else a.removeAttribute('aria-current');
  }
  if (!['editor', 'subtitles'].includes(now)) stopLoop({ pauseMedia: true });
  if (now === 'community') openCommunity();
}
window.addEventListener('hashchange', showSection);

// Page shortcuts never take a key meant for a focused control or the sign-in form.
const OWN_KEYS = 'input, textarea, select, button, a[href], [contenteditable]:not([contenteditable="false"])';
function shortcutTarget(e) {
  const t = e.target;
  if (e.ctrlKey || e.metaKey || e.altKey || e.defaultPrevented) return false;
  if (t instanceof HTMLInputElement || t instanceof HTMLTextAreaElement || t instanceof HTMLSelectElement ||
      t instanceof HTMLButtonElement || t instanceof HTMLAnchorElement) return false;
  if (t instanceof Element && (t.closest(OWN_KEYS) || t.isContentEditable)) return false;
  // The keys act on the editor's controls, so they rest while another section is open.
  return Boolean(state.me && session()) && $('login').hidden && section() === 'editor';
}

document.addEventListener('keydown', (e) => {
  if (!shortcutTarget(e)) return;
  const k = e.key;
  if (k === '{' || (e.shiftKey && (k === '[' || e.code === 'BracketLeft'))) {
    e.preventDefault();
    nudgeOut(-100);
    return;
  }
  if (k === '}' || (e.shiftKey && (k === ']' || e.code === 'BracketRight'))) {
    e.preventDefault();
    nudgeOut(100);
    return;
  }
  const acts = {
    ',': () => stepFrame(-1), '.': () => stepFrame(1),
    '[': () => nudgeInOrTransport(-100), ']': () => nudgeInOrTransport(100),
    i: setIn, I: setIn, o: setOut, O: setOut,
    j: () => stepQueue(1), J: () => stepQueue(1),
    k: () => stepQueue(-1), K: () => stepQueue(-1),
    Enter: () => { if (!e.repeat) void propose(); },
    a: () => { if (!e.repeat) void decide('accept', { autoAdvance: true }); },
    A: () => { if (!e.repeat) void decide('accept', { autoAdvance: true }); },
    x: () => { if (!e.repeat) void decide('reject', { autoAdvance: true }); },
    X: () => { if (!e.repeat) void decide('reject', { autoAdvance: true }); },
    l: () => auditionClip({ toggle: true }), L: () => auditionClip({ toggle: true }),
    t: togglePreviewMute, T: togglePreviewMute,
    u: toggleSound, U: toggleSound,
    s: () => { $('severity').value = String((Number($('severity').value) + 1) % 4); },
    S: () => { $('severity').value = String((Number($('severity').value) + 1) % 4); },
    ' ': () => {
      if (state.loopMode === 'audio' || (state.videoError && state.audioObjectUrl)) {
        if (audioPreview.paused) audioPreview.play().catch(() => {});
        else audioPreview.pause();
        return;
      }
      if (video.paused) video.play().catch(() => {});
      else video.pause();
    },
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

// ---------------- edge finder ----------------

function edgeStatus(text, result = '') {
  const el = $('edgeStatus');
  el.textContent = text;
  el.dataset.result = result;
}

function clearEdgeConfirm() {
  state.edgePending = null;
  $('edgeConfirmBox').hidden = true;
  $('edgeConfirmText').textContent = '';
}

function resetEdgeFinder() {
  state.edgeGen++;
  if (state.edgeAbort) {
    state.edgeAbort.abort();
    state.edgeAbort = null;
  }
  state.edgeSearching = false;
  clearEdgeConfirm();
  edgeStatus('');
  updateEdgeFinderControls();
}

function currentEdgeAnchor() {
  return edgeFinderAnchorMs({
    captureRef: state.captureRef,
    mark: state.mark,
    captures: state.detail?.captures ?? [],
    inMs: state.inMs,
    outMs: state.outMs,
    currentMs: currentMs(),
  });
}

function updateEdgeFinderControls() {
  const area = $('edgeFinderArea');
  const mayMark = Boolean(state.me?.mayMark);
  area.hidden = !mayMark || !state.itemId;
  if (area.hidden) return;
  const anchor = currentEdgeAnchor();
  $('findEdgesBtn').disabled = state.edgeSearching || !canEdit() || anchor == null;
  $('findEdgesBtn').textContent = state.edgeSearching ? 'Finding the scene…' : 'Find the scene';
  $('cancelEdgesBtn').hidden = !state.edgeSearching;
  $('edgeConfirmSend').disabled = state.edgeSearching;
  $('edgeConfirmCancel').disabled = state.edgeSearching;
}

async function startFindEdges() {
  const itemId = state.itemId;
  if (!itemId || state.edgeSearching || !canEdit()) return;
  const atMs = currentEdgeAnchor();
  if (atMs == null) {
    edgeStatus('Choose a saved press or move the player to a moment first.', 'refused');
    return;
  }
  const category = $('category').value || null;
  clearEdgeConfirm();
  state.edgeFor = state.mark?.ref ?? null;

  if (isEdgePictureCategory(category)) {
    const gen = ++state.edgeGen;
    const ctrl = new AbortController();
    state.edgeAbort = ctrl;
    state.edgeSearching = true;
    edgeStatus('Checking how this search would run…');
    updateEdgeFinderControls();
    let planRes;
    try {
      planRes = await marking(`items/${itemId}/find-edges/plan`, { signal: ctrl.signal });
    } catch (err) {
      if (err?.name === 'AbortError' || gen !== state.edgeGen) return;
      state.edgeSearching = false;
      state.edgeAbort = null;
      edgeStatus('Could not check how this search would run.', 'refused');
      updateEdgeFinderControls();
      return;
    }
    if (gen !== state.edgeGen || state.itemId !== itemId) return;
    if (planRes.status !== 200) {
      state.edgeSearching = false;
      state.edgeAbort = null;
      edgeStatus(formatEdgeFinderRefusal(planRes.refusal, planRes.status), 'refused');
      updateEdgeFinderControls();
      return;
    }
    const plan = planRes.body;
    if (plan?.configured && plan.isOutside) {
      if (plan.outsideRule === 'never') {
        state.edgeSearching = false;
        state.edgeAbort = null;
        edgeStatus(formatEdgeFinderRefusal('OutsideModelNotAllowed', 403), 'refused');
        updateEdgeFinderControls();
        return;
      }
      if (plan.insecureOutsideKey) {
        state.edgeSearching = false;
        state.edgeAbort = null;
        edgeStatus(formatEdgeFinderRefusal('InsecureOutsideKey', 422), 'refused');
        updateEdgeFinderControls();
        return;
      }
      if (plan.outsideRule === 'ask') {
        state.edgeSearching = false;
        state.edgeAbort = null;
        state.edgePending = { itemId, atMs, category, host: plan.host };
        $('edgeConfirmText').textContent = edgeFinderConfirmMessage(plan);
        $('edgeConfirmBox').hidden = false;
        edgeStatus('');
        updateEdgeFinderControls();
        $('edgeConfirmSend').focus();
        return;
      }
    }
    await executeFindEdges(itemId, atMs, category, null, Boolean(plan?.configured), gen, ctrl);
    return;
  }

  const gen = ++state.edgeGen;
  const ctrl = new AbortController();
  state.edgeAbort = ctrl;
  state.edgeSearching = true;
  await executeFindEdges(itemId, atMs, category, null, false, gen, ctrl);
}

async function executeFindEdges(itemId, atMs, category, confirmOutside, usesModel, existingGen = null, existingCtrl = null) {
  const gen = existingGen ?? ++state.edgeGen;
  const ctrl = existingCtrl ?? new AbortController();
  state.edgeAbort = ctrl;
  state.edgeSearching = true;
  state.edgeFor = state.mark?.ref ?? null;
  const before = `${state.mark?.ref}|${state.captureRef}|${state.inMs}|${state.outMs}|${$('category').value}`;
  clearEdgeConfirm();
  edgeStatus(usesModel ? 'Checking camera cuts and frames. This can take a few minutes…' : 'Checking nearby camera cuts. This can take a minute…');
  updateEdgeFinderControls();

  const body = { atMs };
  if (category) body.category = category;
  if (confirmOutside) body.confirmOutsideHost = confirmOutside;

  try {
    const res = await marking(`items/${itemId}/find-edges`, { method: 'POST', body, signal: ctrl.signal });
    if (gen !== state.edgeGen || state.itemId !== itemId) return;
    if (res.status === 409 && res.refusal === 'OutsideConfirmationRequired') {
      const planRes = await marking(`items/${itemId}/find-edges/plan`, { signal: ctrl.signal });
      if (gen !== state.edgeGen || state.itemId !== itemId) return;
      const message = planRes.status === 200 ? edgeFinderConfirmMessage(planRes.body) : null;
      if (!message) {
        edgeStatus('Could not tell where the stills would go, so nothing was sent.', 'refused');
        return;
      }
      state.edgePending = { itemId, atMs, category, host: planRes.body.host };
      $('edgeConfirmText').textContent = message;
      $('edgeConfirmBox').hidden = false;
      edgeStatus('');
      return;
    }
    if (res.status !== 200) {
      const sent = res.body?.sentStills > 0 && res.body.host ? ` ${res.body.sentStills} still(s) may already have gone to ${res.body.host}.` : '';
      edgeStatus(formatEdgeFinderRefusal(res.refusal, res.status) + sent, 'refused');
      return;
    }
    if (before !== `${state.mark?.ref}|${state.captureRef}|${state.inMs}|${state.outMs}|${$('category').value}`) {
      edgeStatus('The mark or its times changed during the search, so they were left alone. Search again if you still want a suggestion.', 'refused');
      return;
    }
    const data = res.body;
    if (data?.found && data.startMs != null && data.endMs != null && data.endMs > data.startMs) {
      state.inMs = clampMs(data.startMs);
      state.outMs = clampMs(data.endMs);
      render();
      if (!state.videoError) {
        if (frameNav() && state.fps) void showFrame(frameAt(state.inMs));
        else seekMs(state.inMs);
      }
    }
    edgeStatus(formatEdgeFinderOutcome(data, category, (ms) => fmt(ms, true)), data?.found ? 'proposed' : '');
  } catch (err) {
    if (err?.name === 'AbortError' || gen !== state.edgeGen) {
      if (gen === state.edgeGen) edgeStatus(confirmOutside ? 'Search cancelled. Some stills may already have been sent.' : 'Search cancelled.');
      return;
    }
    edgeStatus('Could not complete the search.', 'refused');
  } finally {
    if (gen === state.edgeGen) {
      state.edgeSearching = false;
      if (state.edgeAbort === ctrl) state.edgeAbort = null;
      updateEdgeFinderControls();
      if (!$('edgeConfirmBox').hidden) $('edgeConfirmSend').focus();
    }
  }
}

$('findEdgesBtn').addEventListener('click', () => void startFindEdges());
$('cancelEdgesBtn').addEventListener('click', () => {
  if (state.edgeAbort) state.edgeAbort.abort();
  state.edgeSearching = false;
  updateEdgeFinderControls();
  $('findEdgesBtn').focus();
});
$('edgeConfirmSend').addEventListener('click', () => {
  const pending = state.edgePending;
  if (!pending || pending.itemId !== state.itemId) { clearEdgeConfirm(); return; }
  void executeFindEdges(pending.itemId, pending.atMs, pending.category, pending.host, true);
});
$('edgeConfirmCancel').addEventListener('click', () => {
  clearEdgeConfirm();
  edgeStatus('Outside search cancelled. Nothing was sent.');
  $('findEdgesBtn').focus();
});

function renderEdgeSettingsKeyHint() {
  $('edgeKeyHint').textContent = state.edgeHasKey
    ? 'A key is saved in an owner-only file on the server and is never shown again.'
    : 'No key saved. Any key you enter is stored in an owner-only file on the server and never shown again.';
  $('edgeClearKeyWrap').hidden = !state.edgeHasKey;
  if (!state.edgeHasKey) $('edgeClearKey').checked = false;
}

async function loadEdgeSettings() {
  const isAdmin = Boolean(state.me?.roles?.includes('admin'));
  $('edgeSettingsPanel').hidden = !isAdmin;
  $('settingsNote').hidden = isAdmin;
  if (!isAdmin) return;
  const res = await marking('edge-finder/settings');
  if (res.status !== 200) {
    $('edgeSettingsStatus').textContent = `Could not read the scene finder settings (${res.refusal ?? res.status}).`;
    return;
  }
  const pic = res.body?.jobs?.pictures;
  if (!pic) return;
  $('edgeEnabled').checked = Boolean(pic.enabled);
  $('edgeAddress').value = pic.address ?? '';
  $('edgeModel').value = pic.model ?? '';
  $('edgeOutsideRule').value = pic.outsideRule ?? 'never';
  $('edgeApiKey').value = '';
  $('edgeClearKey').checked = false;
  state.edgeHasKey = Boolean(pic.hasKey);
  renderEdgeSettingsKeyHint();
}

async function saveEdgeSettings() {
  if (state.edgeSaving) return;
  const enabled = $('edgeEnabled').checked;
  const address = $('edgeAddress').value.trim();
  const model = $('edgeModel').value.trim();
  const outsideRule = $('edgeOutsideRule').value;
  const apiKey = $('edgeApiKey').value.trim();
  const clearKey = $('edgeClearKey').checked;

  if (apiKey && clearKey) {
    $('edgeSettingsStatus').textContent = 'Choose either a new API key or remove the saved key, not both.';
    return;
  }
  if (enabled && (!address || !model)) {
    $('edgeSettingsStatus').textContent = 'Enter both a model address and a model name to enable the picture model.';
    return;
  }

  state.edgeSaving = true;
  $('edgeSettingsSaveBtn').disabled = true;
  $('edgeSettingsStatus').textContent = 'Saving scene finder settings…';
  try {
    const pictures = { enabled, address, model, outsideRule };
    if (apiKey) pictures.apiKey = apiKey;
    if (clearKey) pictures.clearKey = true;
    const res = await marking('edge-finder/settings', { method: 'PUT', body: { jobs: { pictures } } });
    if (res.status !== 200) {
      $('edgeSettingsStatus').textContent = `Could not save settings (${res.refusal ?? res.status}).`;
      return;
    }
    const pic = res.body?.jobs?.pictures;
    $('edgeEnabled').checked = Boolean(pic?.enabled);
    $('edgeAddress').value = pic?.address ?? '';
    $('edgeModel').value = pic?.model ?? '';
    $('edgeOutsideRule').value = pic?.outsideRule ?? 'never';
    $('edgeApiKey').value = '';
    $('edgeClearKey').checked = false;
    state.edgeHasKey = Boolean(pic?.hasKey);
    renderEdgeSettingsKeyHint();
    $('edgeSettingsStatus').textContent = 'Scene finder settings saved.';
  } catch {
    $('edgeSettingsStatus').textContent = 'Could not reach the server to save settings.';
  } finally {
    state.edgeSaving = false;
    $('edgeSettingsSaveBtn').disabled = false;
  }
}

$('edgeSettingsSaveBtn').addEventListener('click', () => void saveEdgeSettings());
$('edgeApiKey').addEventListener('input', () => {
  if ($('edgeApiKey').value.trim()) $('edgeClearKey').checked = false;
});
$('edgeClearKey').addEventListener('change', () => {
  if ($('edgeClearKey').checked) $('edgeApiKey').value = '';
});

async function applyHandoffFocus(itemId, atMs, captureRef) {
  if (!state.detail || state.detail.item?.itemId !== itemId) return;
  const cap = captureRef ? state.detail.captures?.find((c) => c.ref === captureRef) : null;
  if (cap && standardMode() && state.me?.mayMark) {
    seedFromCapture(cap, true);
    if (!state.videoError) {
      const preroll = Math.max(0, (cap.atMs ?? atMs ?? 0) - 4000);
      seekMs(preroll);
    }
    return;
  }
  if (Number.isFinite(atMs) && atMs >= 0) {
    if (state.videoError) {
      status(`Opened from TV handoff at ${fmt(atMs, true)} (direct preview unavailable; type bounds or pick the capture).`, 'seeded');
      return;
    }
    const preroll = Math.max(0, atMs - 4000);
    if (frameNav() && state.fps) await showFrame(frameAt(preroll));
    else seekMs(preroll);
    status(`Jumped to ${fmt(atMs, true)} from TV handoff (4s pre-roll).`, 'seeded');
  }
}

async function checkHandoff() {
  if (!session() || !state.me) return;
  const gen = state.handoffGen;
  try {
    const res = await marking('handoff');
    if (gen !== state.handoffGen) return;
    if (res.status !== 200 || !res.body?.active) {
      state.handoff = null;
      $('handoffBanner').hidden = true;
      return;
    }
    state.handoff = res.body;
    const title = res.body.itemName ?? 'this title';
    $('handoffText').textContent = `Edit "${title}" at ${fmt(res.body.atMs)}?`;
    const who = session()?.name ? `marked as ${session().name}` : 'marked on TV';
    const from = res.body.deviceName ? ` from ${res.body.deviceName}` : '';
    $('handoffSub').textContent = `TV handoff (${who}${from}). Your mark is saved even if you dismiss.`;
    $('handoffBanner').hidden = false;
  } catch { /* ignore transient offline errors */ }
}

$('handoffOpen').addEventListener('click', async () => {
  const h = state.handoff;
  if (!h) return;
  const hasUnsaved = state.inMs != null || state.outMs != null || state.mark != null || state.captureRef != null;
  if (hasUnsaved && !window.confirm(`Open "${h.itemName ?? 'TV title'}" at ${fmt(h.atMs)}? Any unsaved start/end edits on the current view will be replaced.`)) {
    return;
  }
  state.handoffGen++;
  $('handoffBanner').hidden = true;
  state.handoff = null;
  await marking('handoff', { method: 'DELETE' }).catch(() => null);
  if (section() !== 'editor') {
    history.pushState(null, '', '#editor');
    showSection();
  }
  $('itemSelect').value = h.itemId;
  await loadItem(h.itemId);
  await applyHandoffFocus(h.itemId, Number(h.atMs), h.captureRef ?? null);
});

$('handoffDismiss').addEventListener('click', async () => {
  state.handoffGen++;
  $('handoffBanner').hidden = true;
  state.handoff = null;
  await marking('handoff', { method: 'DELETE' }).catch(() => null);
});

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'visible') void checkHandoff();
});

loginForm('Browser', async () => {
  const me = await marking('me');
  if (me.status !== 200) { status(`Cannot use marking (${me.refusal ?? me.status}).`, 'refused'); return; }
  state.me = me.body;
  showSection();
  $('who').replaceChildren(session()?.name ?? '', ' ', piece('span', 'pill', me.body.roles.join(', ') || 'no role'));
  await showTestPlayback();
  await loadEdgeSettings();
  await loadTiming();
  const items = await marking('items');
  const list = items.body?.items ?? [];
  for (const it of list) $('itemSelect').append(new Option(`${it.name} (${it.captures} captures, ${it.marks} marks)`, it.itemId));
  $('libraryPanel').hidden = !state.me.mayMark;
  const params = new URLSearchParams(location.search);
  const wanted = params.get('item');
  const wantedAt = params.has('at') ? Number(params.get('at')) : NaN;
  const wantedCap = params.get('capture');
  if (wanted) {
    $('itemSelect').value = wanted;
    await loadItem(wanted);
    if (Number.isFinite(wantedAt) || wantedCap) {
      await applyHandoffFocus(wanted, wantedAt, wantedCap);
      const clean = new URL(location.href);
      clean.searchParams.delete('at');
      clean.searchParams.delete('capture');
      history.replaceState(null, '', clean.toString());
    }
  }
  else if (state.me.mayMark && list.length === 0) void searchLibrary('');
  render();
  void checkHandoff();
  window.setInterval(() => void checkHandoff(), 15_000);
});
