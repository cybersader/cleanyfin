// Pure helpers for the review page: the scene list, the trimmer's arithmetic and the words it uses. No DOM here, so
// tests/Plugin.Tests/Web/scenes-core.test.mjs can check every rule on its own.

export const MAIN_CATEGORIES = ['nudity', 'sex_scene', 'violence'];
export const MORE_CATEGORIES = ['profanity', 'sexual_dialogue', 'gore', 'disturbing', 'substance_use', 'crude'];
export const CATEGORY_LABELS = {
  nudity: 'Nudity', sex_scene: 'Sex', violence: 'Violence', profanity: 'Bad language', sexual_dialogue: 'Sexual talk',
  gore: 'Blood and gore', disturbing: 'Disturbing', substance_use: 'Drugs or alcohol', crude: 'Crude humor',
};
// The remote's coarse buttons, and the category each one starts from (the same mapping Tools uses).
const PRESS_LABELS = { language: 'Bad language', violence: 'Violence', sex_nudity: 'Sex or nudity', other: 'Something else' };
const HINT = { language: 'profanity', violence: 'violence', sex_nudity: 'nudity' };

export const STATE_LABELS = { check: 'To check', approved: 'Approved', on: 'Turned on', unused: 'Not used' };

export const DEFAULT_SEVERITY = 2;
export const MIN_SELECTION_MS = 100;
export const MAX_VIEW_MS = 20 * 60_000;
export const PREVIEW_PAD_MS = 3000;
const MAX_LEAD_MS = 60_000;
const SNAP_PX = 10;
export const HANDLE_PX = 18;
// Room beside the scene when the strip settles: a quarter of the scene, and never less than 3 seconds.
const CONTEXT_MS = 3000;
const CONTEXT = 0.25;
const PRESS_NEAR_MS = 15_000;
const TOUCH_PX = 44;

const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
const plural = (n, one, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

// ---------------- times ----------------

/** 1:05:19, or 1:05:19.5 with tenths. Both start from the same rounded tenth, so 14.98 reads 0:15 and 0:15.0. */
export function clock(ms, tenths = false) {
  const t = Math.round(Math.max(0, ms) / 100);
  const s = Math.floor(t / 10);
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const ss = String(s % 60).padStart(2, '0') + (tenths ? `.${t % 10}` : '');
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${ss}` : `${m}:${ss}`;
}

/** "6.3 seconds", "9 seconds", "1 minute 12 seconds". */
export function howLong(ms, tenths = true) {
  if (ms >= 59_950) {
    const s = Math.round(ms / 1000);
    return s % 60 ? `${plural(Math.floor(s / 60), 'minute')} ${plural(s % 60, 'second')}` : plural(s / 60, 'minute');
  }
  const s = tenths ? Math.round(ms / 100) / 10 : Math.max(1, Math.round(ms / 1000));
  return `${tenths ? s.toFixed(1) : s} ${s === 1 ? 'second' : 'seconds'}`;
}

export function titleOf(item) {
  if (!item?.seriesName) return item?.name ?? '';
  const where = item.season != null && item.episode != null ? `, season ${item.season} episode ${item.episode}` : '';
  return `${item.seriesName}${where}: ${item.name}`;
}

// ---------------- scenes: one row per scene, whether it is still a press or already a mark ----------------

/**
 * Where a fresh press starts: the server's search window, which reaches back for the time it takes to press. A phone that
 * had lost touch with the TV can report a window of many minutes; that much is never offered as a skip.
 */
export function pressRange(press, durationMs = null) {
  const from = press.atMs - Math.min(press.window?.beforeMs ?? 5000, MAX_LEAD_MS);
  const to = (press.endAtMs ?? press.atMs) + Math.min(press.window?.afterMs ?? 1500, MAX_LEAD_MS);
  const hi = durationMs > 0 ? durationMs : Number.MAX_SAFE_INTEGER;
  const startMs = clamp(Math.round(from), 0, Math.max(0, hi - MIN_SELECTION_MS));
  return { startMs, endMs: clamp(Math.round(to), startMs + MIN_SELECTION_MS, Math.max(hi, startMs + MIN_SELECTION_MS)) };
}

const isOpen = (m) => m.state === 'proposed' || m.state === 'accepted';

/** When the button was pressed, in movie time. A press made while watching a filtered copy counts on that copy's clock. */
const pressTime = (press) => (press && (press.clock?.kind ?? 'source') === 'source' ? press.atMs : null);

/**
 * The title's scenes in movie order. A press that became a mark is that mark's row, never a second one; a dropped mark
 * keeps a row only while nothing newer stands for the same press. A mark made on a file that was replaced is back to
 * "to check", because its times describe the old file.
 */
export function buildScenes(detail) {
  const presses = new Map((detail?.captures ?? []).map((c) => [c.ref, c]));
  const durationMs = detail?.binding?.durationMs || detail?.item?.runtimeMs || null;
  const marks = detail?.marks ?? [];
  const taken = new Set();
  const scenes = [];
  const add = (mark, press) => {
    const replaced = Boolean(mark && detail.binding && mark.fileChanged && isOpen(mark));
    const refined = mark?.boundsSource === 'reviewer';
    const pressMs = pressTime(press);
    // Without a movie time of its own a press uses its mark's; without a mark either, only Tools can place it.
    const unplaced = !mark && pressMs == null;
    const range = unplaced ? { startMs: 0, endMs: 0 }
      : !refined && pressMs != null ? pressRange(press, durationMs) : { startMs: mark.startMs, endMs: mark.endMs };
    const state = !mark || mark.state === 'proposed' || replaced ? 'check'
      : mark.state !== 'accepted' ? 'unused' : mark.turnedOn === 'current' ? 'on' : 'approved';
    const id = press && !taken.has(press.ref) ? press.ref : mark.ref;
    if (press) taken.add(press.ref);
    scenes.push({
      id, mark: mark ?? null, press: press ?? null, state, replaced, refined, unplaced, pressMs, ...range,
      atMs: unplaced ? Number.MAX_SAFE_INTEGER : refined ? mark.startMs : pressMs ?? range.startMs,
      category: mark?.category ?? HINT[press?.category] ?? (CATEGORY_LABELS[press?.category] ? press.category : null),
      label: CATEGORY_LABELS[mark?.category] ?? PRESS_LABELS[press?.category] ?? CATEGORY_LABELS[press?.category] ?? 'Not labeled yet',
      severity: mark?.severity ?? DEFAULT_SEVERITY,
      action: mark?.action ?? 'skip',
      // The TV follows the last version turned on, so an edit or a drop only counts after turning on again.
      behind: Boolean(mark?.turnedOn) && state !== 'on',
    });
  };
  const pressOf = (m) => (m.provenance?.from ?? []).map((r) => presses.get(r)).find(Boolean) ?? null;
  const redone = standing(detail, ['proposed']);
  // Marks on the current file come first, so they, not a leftover from the old file, stand for the press.
  for (const m of marks.filter(isOpen).sort((a, b) => Number(Boolean(a.fileChanged)) - Number(Boolean(b.fileChanged)))) {
    // Placed again on the new file and waiting for approval: approving that one retires this one. The server only knows
    // which one is meant when the press has a single mark on an old file, so of several each keeps its row.
    if (!(m.fileChanged && fromAny(m, redone) && onlyOldOne(marks, m))) add(m, pressOf(m));
  }
  for (const m of marks.filter((x) => !isOpen(x)).reverse()) {
    const press = pressOf(m);
    if (!press || !taken.has(press.ref)) add(m, press);
  }
  for (const c of presses.values()) if (!taken.has(c.ref)) add(null, c);
  return scenes.sort((a, b) => a.atMs - b.atMs || a.id.localeCompare(b.id));
}

const fromAny = (m, refs) => (m.provenance?.from ?? []).some((r) => refs.has(r));

const onlyOldOne = (marks, m) => marks.filter((x) => x.fileChanged && fromAny(x, new Set(m.provenance?.from ?? []))).length === 1;

/** Presses that a mark on the current file, in one of these states, stands for. */
function standing(detail, states) {
  if (!detail?.binding) return new Set();
  return new Set((detail.marks ?? []).filter((m) => !m.fileChanged && states.includes(m.state)).flatMap((m) => m.provenance?.from ?? []));
}

/** Every mark that came from a press, as this page has it: the server refuses a decision when that is no longer true. */
export const knownMarks = (detail, pressRef) => (detail?.marks ?? []).filter((m) => (m.provenance?.from ?? []).includes(pressRef))
  .map((m) => ({ ref: m.ref, rev: m.rev, state: m.state }));

/** Row text under the time: what it is, how long, and anything the parent has to know about it. */
export function sceneNote(s) {
  if (s.unplaced) return `${s.label}, pressed in a filtered copy`;
  const parts = [s.label];
  if (s.refined) parts.push(`${s.action === 'mute' ? 'muted for ' : ''}${howLong(s.endMs - s.startMs, false)}`);
  if (s.replaced) parts.push('the movie file was replaced');
  else if (s.behind) parts.push(s.state === 'unused' ? 'still on the TV for now' : 'changed since it was turned on');
  return parts.join(', ');
}

/**
 * Counts for the heading and the bottom bar. "turnOff" are dropped marks the TV still follows, counted from the marks
 * themselves: one of two marks from the same press has no row of its own once it is dropped, but its skip is still on.
 */
export function tally(scenes, detail) {
  const n = (f) => scenes.filter(f).length;
  const now = standing(detail, ['proposed', 'accepted']);
  const dropped = (detail?.marks ?? []).filter((m) => !isOpen(m) && m.turnedOn && !(detail.binding && m.fileChanged && fromAny(m, now)));
  return {
    toCheck: n((s) => s.state === 'check'), turnOn: n((s) => s.state === 'approved'), on: n((s) => s.state === 'on'),
    again: n((s) => s.state === 'approved' && s.behind),
    turnOff: dropped.length, onButUnchecked: n((s) => s.state === 'check' && s.behind && !s.replaced),
    // While any scene of a replaced file is open the server turns nothing on, even one waiting behind its new version.
    blocked: Boolean(detail?.binding) && (detail.marks ?? []).some((m) => m.fileChanged && isOpen(m)),
    onlySkips: scenes.filter((s) => s.state === 'approved').every((s) => s.action === 'skip' || s.action === 'cut'),
  };
}

export function turnOnLabel(t) {
  const what = (n) => (t.onlySkips ? plural(n, 'approved skip') : plural(n, 'approved scene'));
  if (t.blocked || (!t.turnOn && !t.turnOff)) return '';
  // A scene that is on but has a newer version to check goes off too, so the button says so before the tap.
  const off = t.turnOff + (t.onButUnchecked ?? 0);
  if (t.turnOn && off) return `Turn on ${t.turnOn} and turn off ${off}`;
  if (t.turnOn) return `Turn on ${what(t.turnOn)}`;
  return `Turn off ${plural(off, t.onButUnchecked ? 'scene' : 'dropped scene')}`;
}

/** Why the button above also turns something off that nobody dropped; null when it does not. */
export function turnOffWarning(t) {
  if (!t.onButUnchecked || !turnOnLabel(t)) return null;
  return t.onButUnchecked === 1
    ? '1 scene is on now but has a newer version to check. The button below turns it off until you approve that version.'
    : `${t.onButUnchecked} scenes are on now but have newer versions to check. The button below turns them off until you approve those versions.`;
}

/** Why approved scenes cannot be turned on yet after the movie file was replaced; null when nothing is waiting for that. */
export const blockedNote = (t) => (t.blocked && (t.turnOn || t.turnOff)
  ? 'The movie file was replaced, so nothing can be turned on until every scene from the old file is approved again or not used.' : null);

export function listHeading(t, total, fileKnown = true) {
  if (total === 0) return { head: 'No scenes in this movie yet', sub: 'Press your Cleanyfin button on the TV remote during the movie, or use Mark on your phone.' };
  if (t.toCheck) return { head: `${plural(t.toCheck, 'scene')} to check`, sub: null };
  if (t.turnOn || t.turnOff) return { head: 'All scenes are checked', sub: t.turnOn ? 'One step left: turn them on with the button below.' : 'One step left: use the button below so the TV follows.' };
  // Without a checked file nothing is claimed about what the TV does.
  if (!fileKnown) return { head: 'All scenes are checked', sub: '' };
  return { head: 'All scenes are checked', sub: t.on ? 'The approved scenes are turned on.' : 'None of them are used.' };
}

export function movieNote(item) {
  if (item.toCheck > 0) return `${item.toCheck} to check`;
  return item.waiting > 0 ? 'Not turned on yet' : 'All checked';
}

/**
 * Whether this person can take a scene to check a step further. In a home where a second person approves, a scene they
 * saved themselves waits for someone else; a marker who may not approve can only save their own rough presses.
 */
export function canAct(scene, me) {
  if (!me || scene.unplaced || scene.state !== 'check') return false;
  const m = scene.mark;
  if (!m || (me.mayReview && (me.selfApproval !== false || scene.replaced))) return true;
  const mine = m.provenance?.by === me.user;
  if (!scene.refined) return Boolean(me.mayReview) || mine;
  return Boolean(me.mayReview) && !mine && m.editedBy !== me.user;
}

/** The next scene this person can act on after this one in movie order, wrapping once; null when none is left. */
export function nextToCheck(scenes, id, me) {
  const i = scenes.findIndex((s) => s.id === id);
  for (let k = 1; k <= scenes.length; k++) {
    const s = scenes[(i + k + scenes.length) % scenes.length];
    if (s.id !== id && canAct(s, me)) return s.id;
  }
  return null;
}

/** Whether what is on screen differs from what the mark already holds (a bare press always needs saving). */
export function needsSaving(scene, v) {
  const m = scene.mark;
  return !m || !scene.refined || m.startMs !== v.startMs || m.endMs !== v.endMs || m.category !== v.category ||
    m.severity !== v.severity || m.action !== v.action;
}

/**
 * An exact cut promises that no frame leaks, which this page's playback clock cannot back. One left as it was is fine;
 * new times for it, or the same times on a new file, need the measured timing in Tools.
 */
export function cutNeedsTools(scene, v) {
  const m = scene.mark;
  return v.action === 'cut' && (scene.replaced || m?.action !== 'cut' || !scene.refined || m.startMs !== v.startMs || m.endMs !== v.endMs);
}

/** The exact values to save. A household label stays only while the category it belongs to does. */
export function exactValues(scene, v) {
  const out = { startMs: Math.round(v.startMs), endMs: Math.round(v.endMs), category: v.category, severity: v.severity, action: v.action };
  if (scene.mark?.subcategory && scene.mark.category === v.category) out.subcategory = scene.mark.subcategory;
  return out;
}

// ---------------- trimmer ----------------

const length = (durationMs) => (durationMs > 0 ? durationMs : Number.MAX_SAFE_INTEGER);

/**
 * The scene as large as it can be while both handles keep room to move outwards, so a thumb can place them finely. A press
 * close by stays in sight. The view may begin before the movie does: that keeps the handle of a scene at 0:00 away from the
 * screen's edge, where a phone takes a swipe as Back.
 */
export function fitView({ startMs, endMs, pressMs = null }) {
  let lo = startMs;
  let hi = endMs;
  if (Number.isFinite(pressMs) && Math.max(hi, pressMs) - Math.min(lo, pressMs) <= Math.max(PRESS_NEAR_MS, (hi - lo) * 1.5)) {
    lo = Math.min(lo, pressMs);
    hi = Math.max(hi, pressMs);
  }
  const room = Math.max(CONTEXT_MS, (hi - lo) * CONTEXT);
  return { a: lo - room, b: hi + room };
}

/** Whether a finished drag left a view worth keeping: both handles with room around them, and the scene not lost in it. */
export function settled(view, fit, startMs, endMs) {
  return reachable(view, startMs, endMs) && fit.b - fit.a >= (view.b - view.a) * 0.6;
}

export const toFraction = (view, ms) => (ms - view.a) / (view.b - view.a);
export const toMs = (view, fraction) => view.a + fraction * (view.b - view.a);

/** Shows more of the movie on one side while a handle is held at that edge. The other side stays, so both handles do. */
export function growView(view, side, byMs, durationMs = null) {
  const span = view.b - view.a;
  const by = Math.min(byMs, Math.max(0, MAX_VIEW_MS - span));
  // It stops a little past the end of the movie, so the handle can still be put exactly there.
  const past = span * 0.15;
  return side < 0 ? { a: Math.min(view.a, Math.max(-past, view.a - by)), b: view.b }
    : { a: view.a, b: Math.max(view.b, Math.min(length(durationMs) + past, view.b + by)) };
}

/** Whether both ends sit far enough inside the view to be taken hold of again. */
export function reachable(view, startMs, endMs) {
  const pad = (view.b - view.a) * 0.14;
  return startMs - view.a >= pad && view.b - endMs >= pad;
}

/** Moves one end, keeping it inside the movie and on its own side of the other end. */
export function moveEnd(which, ms, { startMs, endMs }, durationMs = null) {
  return which === 'start'
    ? { startMs: Math.round(clamp(ms, 0, Math.max(0, endMs - MIN_SELECTION_MS))), endMs }
    : { startMs, endMs: Math.round(clamp(ms, startMs + MIN_SELECTION_MS, length(durationMs))) };
}

/** The nearest cut within about 10 px, else the time itself to a tenth of a second. Dragging further pulls it free. */
export function snap(ms, cuts, msPerPx, px = SNAP_PX) {
  let best = null;
  for (const c of cuts) if (Math.abs(c - ms) <= px * msPerPx && (best == null || Math.abs(c - ms) < Math.abs(best - ms))) best = c;
  return best ?? Math.round(ms / 100) * 100;
}

/**
 * How far each handle's 44 px touch area reaches into the selection. The handles sit outside it, so on a short selection
 * the areas move outwards instead of covering each other.
 */
export const handleInset = (selectionPx) => clamp(Math.floor(selectionPx / 2), 0, (TOUCH_PX - HANDLE_PX) / 2);

/** Real camera cuts only. The first shot starts where the search did, and long shots are cut into pieces that are not cuts. */
export const cutsFrom = (shots) => (Array.isArray(shots) ? shots.filter((s) => s.cutStart === true).map((s) => s.startMs) : []);

export const mergeCuts = (a, b) => [...new Set([...a, ...b])].sort((x, y) => x - y);

// ---------------- preview ----------------

export function previewPlan({ startMs, endMs, action }, durationMs = null) {
  return { fromMs: Math.max(0, startMs - PREVIEW_PAD_MS), toMs: Math.min(length(durationMs), endMs + PREVIEW_PAD_MS), startMs, endMs, action };
}

/** What the player should do at this moment of a preview: play, stay silent, jump past the scene, or stop. */
export function previewStep(plan, nowMs) {
  if (nowMs >= plan.toMs) return 'stop';
  if (nowMs < plan.startMs || nowMs >= plan.endMs) return 'play';
  // A scene that is only noted plays as usual on the TV, so it does here too.
  return { mute: 'silent', skip: 'jump', cut: 'jump' }[plan.action] ?? 'play';
}

// ---------------- words ----------------

const PICTURE = ['nudity', 'sex_scene', 'violence', 'gore', 'disturbing', 'substance_use'];

/** What a search suggested, short enough for the phone, with every warning the longer wording in Tools carries. */
export function finderNote(r, category) {
  if (!r || typeof r !== 'object') return 'The search returned nothing. Try again.';
  const found = r.found && r.startMs != null && r.endMs != null;
  const stills = Number.isFinite(r.sentStills) ? r.sentStills : 0;
  if (r.basis === 'cuts') {
    if (!found) return 'No camera cut was found near your press, so nothing was changed.';
    const parts = ['This is only the shot around your press. The scene may be longer, so check both ends.'];
    if (r.mayContinueBefore) parts.push('The start is where the search stopped, not a camera cut.');
    if (r.mayContinueAfter) parts.push('The end is where the search stopped, not a camera cut.');
    parts.push(!category ? 'Choose what it is first to search the whole scene.'
      : PICTURE.includes(category) ? 'To search the whole scene, set up a picture model in Tools.'
        : `Pictures cannot show ${CATEGORY_LABELS[category]?.toLowerCase() ?? 'this'}, so the whole scene was not searched.`);
    return parts.join(' ');
  }
  if (!found) {
    const parts = [`Nothing like this was found around your press${stills ? ` in ${plural(stills, 'still')}` : ''}, so nothing was changed.`];
    if (r.uncertain) parts.push('The picture model could not judge some shots.');
    if (r.mayContinueBefore) parts.push('It ran out of stills before checking everything near your press.');
    return parts.join(' ');
  }
  const parts = [`Suggested from ${plural(stills, 'still')}. Check both ends.`];
  if (r.estimatedStart || r.estimatedEnd) {
    const which = r.estimatedStart && r.estimatedEnd ? 'Both ends are estimates' : `The ${r.estimatedStart ? 'start' : 'end'} is an estimate`;
    parts.push(`${which} and can be a few seconds off, because there is no camera cut there.`);
  }
  if (r.mayContinueBefore && r.mayContinueAfter) parts.push('The scene may go on before and after this.');
  else if (r.mayContinueBefore) parts.push('The scene may start earlier.');
  else if (r.mayContinueAfter) parts.push('The scene may go on longer.');
  if (r.uncertain) parts.push('It includes a shot the picture model could not judge.');
  if (r.stoppedEarly) parts.push('The search ran out of time, so the scene may be longer at either end.');
  return parts.join(' ');
}

const TYPE_NAMES = { Commercial: 'Commercials', Intro: 'Intros', Outro: 'Outros', Preview: 'Previews', Recap: 'Recaps' };

/** What turning on did, including what the TV will not do yet. */
export function turnedOnMessage(b, { dropped = 0 } = {}) {
  const skips = b.emittedSkipSegments ?? 0;
  const muted = b.emittedMutes ?? 0;
  const notes = b.notes ?? 0;
  const left = Math.max(0, (b.annotations ?? 0) - skips - muted - notes);
  const type = b.segmentType ?? 'Commercial';
  const parts = [];
  if (!b.annotations) parts.push('Done. Nothing in this movie is skipped any more.');
  else if (skips) parts.push(`Done. ${plural(skips, 'skip is', 'skips are')} turned on for this movie.`);
  else parts.push('Saved, but this movie has no skips.');
  if (b.segmentsRefreshed === false) parts.push('Jellyfin has not picked up the change yet. It takes effect after its next media segment scan.');
  if (skips) {
    parts.push(type === 'Unknown'
      ? 'The TV app Wholphin ignores the segment type chosen in the Cleanyfin plugin settings, so choose another type there.'
      : `In the TV app Wholphin, Skip ${TYPE_NAMES[type] ?? type} has to be on.`);
  }
  if (muted) parts.push(`${plural(muted, 'scene is', 'scenes are')} muted, not skipped. That works in Jellyfin's web player, and on a TV only with muting turned on in the Cleanyfin TV app.`);
  if (notes) parts.push(`${plural(notes, 'scene is a note only', 'scenes are notes only')}, so the TV plays it as usual.`);
  if (left) parts.push(`${plural(left, 'scene was', 'scenes were')} left out by the category or length limits in the Cleanyfin plugin settings.`);
  if (dropped) parts.push(`${plural(dropped, 'scene that was on is', 'scenes that were on are')} off until you approve the new version.`);
  return parts.join(' ');
}

/** Progress of the one-time file check that has to finish before anything can be approved. */
export function fileNote(detail) {
  if (!detail || detail.binding) return null;
  const e = detail.edition ?? {};
  if (e.state === 'queued' || e.state === 'verifying') {
    const done = e.bytesTotal > 0 ? `, ${Math.floor((100 * e.bytesDone) / e.bytesTotal)}% done` : '';
    return { busy: true, text: `Checking the movie file${done}. You can trim now and approve when this is finished.` };
  }
  if (detail.bindingRefusal === 'BindingMismatch') {
    return { busy: false, text: 'The movie file has changed since Jellyfin last looked at it. Scan the library in Jellyfin, then open this page again.' };
  }
  return { busy: false, text: 'Cleanyfin cannot work with this movie file, so scenes in it cannot be approved. The Editor in Tools shows the reason.' };
}

/** What went wrong and what to do about it. */
export function problem(res, doing = 'save this') {
  const known = {
    NotAPerson: 'This sign-in does not belong to a person. Sign out, then sign in with your own Jellyfin account.',
    NotPermitted: 'Your account may not do this. Ask a household reviewer.',
    UnknownMember: 'Your account is not part of this household yet. Ask the person who runs Jellyfin to add you.',
    SecondReviewerRequired: 'Saved. Your household asks a second person to approve each scene, so someone else has to approve this one.',
    StaleRevision: 'Someone changed this scene while it was open. This is the newest version. Check it and approve again.',
    FileReplaced: 'The movie file was replaced while this scene was open, so its start and end were set again. Check them and approve again.',
    UnknownItem: 'This movie is no longer in your library, or your account cannot see it.',
    FilteredItemNotSupported: 'This is a filtered copy. Open the original movie instead.',
    VerificationPending: 'The movie file is still being checked. Try again when that is finished.',
    UnverifiedBinding: 'Cleanyfin cannot work with this movie file. The Editor in Tools shows the reason.',
    FileChanged: 'The movie file was replaced after some scenes were approved. Check the scenes marked "the movie file was replaced" first.',
    LimitExceeded: 'That was too much to save at once. Try again with fewer scenes.',
    StoreUnavailable: 'Jellyfin could not write to its disk. Check that it is not full, then try again.',
    ConceptDeprecated: 'This scene has an old household label. Change it in Tools.',
  };
  known.NotProposed = known.StaleRevision;
  const text = known[res?.refusal];
  if (text) return text;
  if (res?.status === 409) return 'The record of household scenes could not be read, so nothing was changed. The person who runs Jellyfin should check its log.';
  if (!res?.status) return `Could not reach Jellyfin to ${doing}. Check the connection and try again.`;
  return `Could not ${doing}. Try again, and check the Jellyfin log if it keeps happening (error ${res.refusal ?? res.status}).`;
}
