// Pure helpers for the tools page, with the scene-finder wording the review page shares, kept free of the DOM so they can be checked on their own.

export const STANDARD_NOTE = 'Standard browser timing (not frame-qualified for zero-leak cuts; ready for best-effort Jellyfin skip segments).';
export const MAX_AUDIO_PREVIEW_MS = 15_000;
export const EDGE_PICTURE_CATEGORIES = ['nudity', 'sex_scene', 'violence', 'gore', 'disturbing', 'substance_use'];

export function isEdgePictureCategory(category) {
  return typeof category === 'string' && EDGE_PICTURE_CATEGORIES.includes(category);
}

/** Resolves the source-clock anchor timestamp (ms) for an edge-finder search, preferring a saved press. */
export function edgeFinderAnchorMs({ captureRef = null, mark = null, captures = [], inMs = null, outMs = null, currentMs = null } = {}) {
  const list = Array.isArray(captures) ? captures : [];
  if (captureRef) {
    const cap = list.find((c) => c.ref === captureRef);
    if (cap && Number.isFinite(cap.atMs) && cap.atMs >= 0) return Math.round(cap.atMs);
  }
  if (mark && Array.isArray(mark.provenance?.from)) {
    const cap = list.find((c) => mark.provenance.from.includes(c.ref));
    if (cap && Number.isFinite(cap.atMs) && cap.atMs >= 0) return Math.round(cap.atMs);
  }
  if (Number.isFinite(inMs) && Number.isFinite(outMs) && outMs > inMs) {
    return Math.round((inMs + outMs) / 2);
  }
  if (Number.isFinite(inMs) && inMs >= 0) return Math.round(inMs);
  if (Number.isFinite(currentMs) && currentMs >= 0) return Math.round(currentMs);
  return null;
}

/** Plain confirmation prompt shown before sending movie stills to an outside address under "ask". */
export function edgeFinderConfirmMessage(plan) {
  if (typeof plan?.host !== 'string' || !plan.host.trim()) return null;
  const maxStills = Number.isFinite(plan?.maxStills) && plan.maxStills > 0 ? plan.maxStills : 24;
  return `This sends up to ${maxStills} stills from this movie to ${plan.host.trim()}. Send them?`;
}

/** Plain summary of an edge-finder response for the reviewer status line. */
export function formatEdgeFinderOutcome(result, category, formatTime) {
  const fmtTime = typeof formatTime === 'function' ? formatTime : (ms) => `${ms} ms`;
  if (!result || typeof result !== 'object') return 'The scene finder returned no result.';

  if (result.basis === 'cuts') {
    if (!result.found || result.startMs == null || result.endMs == null) {
      return 'Found no camera cut near that press. Start and end were not changed.';
    }
    const span = `${fmtTime(result.startMs)} to ${fmtTime(result.endMs)}`;
    const why = category && !isEdgePictureCategory(category)
      ? `Picture models do not check ${category.replaceAll('_', ' ')}.`
      : !category ? 'Pick a category such as nudity or violence to check the whole scene with a picture model.'
        : 'No picture model is set up.';
    const open = result.mayContinueBefore ? ' The start is only where the search stopped, not a camera cut.'
      : result.mayContinueAfter ? ' The end is only where the search stopped, not a camera cut.' : '';
    return `This is only the shot around your press, ${span}. The scene may be longer, so watch both ends before saving.${open} ${why}`;
  }

  const stills = Number.isFinite(result.sentStills) ? result.sentStills : 0;
  const stillText = `${stills} still${stills === 1 ? '' : 's'}`;
  if (!result.found || result.startMs == null || result.endMs == null) {
    const checked = stills > 0 ? ` after checking ${stillText}` : '';
    const uncertainNote = result.uncertain ? ' The model could not judge some shots.' : '';
    const ranOut = result.mayContinueBefore ? ' It reached the limit on stills before checking everything near the press.' : '';
    return `No matching shots were found around that press${checked}.${uncertainNote}${ranOut} Start and end were not changed.`;
  }

  const span = `${fmtTime(result.startMs)} to ${fmtTime(result.endMs)}`;
  const parts = [`Suggested ${span} from camera cuts and ${stillText}.`];
  if (result.estimatedStart || result.estimatedEnd) {
    const which = result.estimatedStart && result.estimatedEnd ? 'Both ends are estimates' : result.estimatedStart ? 'The start is an estimate' : 'The end is an estimate';
    parts.push(`${which}, because no camera cut was found there. It can be a few seconds off.`);
  }
  if (result.mayContinueBefore && result.mayContinueAfter) {
    parts.push('The scene may continue before and after this range.');
  } else if (result.mayContinueBefore) {
    parts.push('The scene may start earlier than this range.');
  } else if (result.mayContinueAfter) {
    parts.push('The scene may continue past this range.');
  }
  if (result.uncertain) {
    parts.push('Includes an adjacent shot the model could not judge.');
  }
  if (result.stoppedEarly) parts.push('The search ran out of time, so the scene may be longer at either end.');
  parts.push('Check the edges and save when ready.');
  return parts.join(' ');
}

export function formatEdgeFinderRefusal(refusal, status) {
  return ({
    OutsideModelNotAllowed: 'This model resolves outside your home network, and outside picture searches are turned off.',
    OutsideConfirmationRequired: 'Confirm before sending stills to an outside address.',
    InsecureOutsideKey: 'Refused to send an API key over plain HTTP to an outside address. Use HTTPS instead.',
    SearchAlreadyRunning: 'Another search is already running. Wait for it to finish and try again.',
    ModelUnavailable: 'Could not reach the picture model.',
    EdgeFinderSettingsChanged: 'The scene finder settings changed during this search, so it stopped.',
    ModelTimeout: 'The picture model took too long to answer.',
    ModelRedirectRefused: 'The picture model returned a redirect, which Cleanyfin refuses.',
    ModelResponseTooLarge: 'The picture model returned a response that was too large.',
    AuditUnavailable: 'Could not write the outside search audit log, so nothing was sent.',
    MediaEncoderUnavailable: 'FFmpeg is not configured on this Jellyfin server.',
    MediaDecodeFailed: 'Could not read camera cuts from this media file.',
    SearchTimedOut: 'The search timed out before finishing.',
    NotPermitted: 'Your account is not permitted to use the scene finder.',
    UnknownItem: 'This media item is not available for the scene finder.',
    FilteredItemNotSupported: 'Open the original title instead of a filtered copy.',
  })[refusal] ?? `The search failed (${refusal ?? status}).`;
}

/** "ss", "mm:ss", "hh:mm:ss", each with an optional ".mmm": whole source milliseconds, or null. */
export function parseTime(text) {
  const m = String(text).trim().match(/^(?:(?:(\d+):)?(\d{1,2}):)?(\d+)(?:\.(\d{1,3}))?$/);
  if (!m) return null;
  const [h, mm, ss] = [Number(m[1] ?? 0), Number(m[2] ?? 0), Number(m[3])];
  if ((m[2] != null && ss > 59) || (m[1] != null && mm > 59)) return null;
  return ((h * 60 + mm) * 60 + ss) * 1000 + Number((m[4] ?? '0').padEnd(3, '0'));
}

/** A phone capture's starting bracket: its span, or 2 s either side of a single press (never before 0). */
export function captureBracket(c) {
  return c.kind === 'span' && c.endAtMs != null
    ? [Math.max(0, c.atMs), Math.max(0, c.endAtMs)]
    : [Math.max(0, c.atMs - 2000), Math.max(0, c.atMs + 2000)];
}

/** True when a subtitle suggestion carries R10 context-check flags (homograph, SDH bracket, or speaker prefix match). */
export function needsContextCheck(flags) {
  return Array.isArray(flags) && (flags.includes('homograph') || flags.includes('sdh') || flags.includes('speaker-prefix'));
}

/** True when a mark originated from an external filter import and is blocked from Hub CC0 sharing. */
export function isExternalImportMark(m) {
  if (!m) return false;
  if (m.externalImport === true) return true;
  const license = m.provenance?.license;
  if (license === 'external-import') return true;
  return license === 'household-private' && String(m.provenance?.method ?? '').startsWith('import:');
}

/** True strictly while currentMs falls inside [inMs, outMs) and simulated mute preview is active. */
export function shouldSimulateMute(currentMs, inMs, outMs, previewMuteEnabled) {
  if (!previewMuteEnabled) return false;
  if (!Number.isFinite(currentMs) || !Number.isFinite(inMs) || !Number.isFinite(outMs)) return false;
  if (outMs <= inMs) return false;
  return currentMs >= inMs && currentMs < outMs;
}

export function effectiveMuted(userMuted, simulatedMute) {
  return Boolean(userMuted || simulatedMute);
}

/**
 * Computes a bounded audition clip window [max(0, inMs - 2000), outMs + 1000] clamped to durationMs
 * and the server's 15-second ceiling so /audio-preview always succeeds cleanly.
 */
export function auditionWindow(inMs, outMs, durationMs = null, maxSpanMs = MAX_AUDIO_PREVIEW_MS) {
  if (!Number.isFinite(inMs) || !Number.isFinite(outMs) || outMs <= inMs) return null;
  const maxDur = Number.isFinite(durationMs) && durationMs > 0 ? Math.round(durationMs) : null;
  let start = Math.max(0, Math.round(inMs) - 2000);
  let end = Math.round(outMs) + 1000;
  if (maxDur != null) {
    start = Math.min(start, Math.max(0, maxDur - 1));
    end = Math.min(end, maxDur);
  }
  if (end - start > maxSpanMs) {
    end = start + maxSpanMs;
    if (maxDur != null) end = Math.min(end, maxDur);
  }
  if (end <= start) return null;
  return [start, end];
}

/** Triage progress counters for the current item's mark list. */
export function triageStats(marks) {
  const list = Array.isArray(marks) ? marks : [];
  const total = list.length;
  const reviewed = list.filter((m) => m.state !== 'proposed').length;
  const proposed = total - reviewed;
  return { total, reviewed, proposed };
}

/** Steps forward (+1) or backward (-1) through the mark queue, returning the target mark ref or null. */
export function nextMarkInQueue(marks, currentRef, delta) {
  const list = Array.isArray(marks) ? marks : [];
  if (list.length === 0) return null;
  const idx = currentRef ? list.findIndex((m) => m.ref === currentRef) : -1;
  if (idx < 0) return delta >= 0 ? list[0].ref : list[list.length - 1].ref;
  const next = (idx + (delta >= 0 ? 1 : -1) + list.length) % list.length;
  return list[next].ref;
}

/** Finds the next unreviewed (proposed) mark after afterRef, wrapping once around the queue. */
export function nextUnreviewedMark(marks, afterRef) {
  const list = Array.isArray(marks) ? marks : [];
  if (list.length === 0) return null;
  const idx = afterRef ? list.findIndex((m) => m.ref === afterRef) : -1;
  for (let offset = 1; offset <= list.length; offset++) {
    const candidate = list[(idx + offset + list.length) % list.length];
    if (candidate.ref !== afterRef && candidate.state === 'proposed') return candidate.ref;
  }
  return null;
}

const PLURAL = { Commercial: 'Commercials', Intro: 'Intros', Outro: 'Outros', Preview: 'Previews', Recap: 'Recaps' };

/** What a publish did, honestly: how many marks the TV can skip, as which segment type, and whether Jellyfin has them yet. */
export function publishMessage(b) {
  const type = b.segmentType ?? 'Commercial';
  const skips = b.emittedSkipSegments ?? 0;
  const other = b.notNativelySkippable ?? 0;
  const dropped = Math.max(0, b.annotations - skips - other);
  const parts = [`Published ${b.annotations} accepted mark(s) as ${b.snapshotRev}.`,
    `${skips} became best-effort ${type} skip segment(s).`];
  if (other) parts.push(`${other} mute or note-only mark(s) cannot be skipped natively and were not sent as skips.`);
  if (dropped) parts.push(`${dropped} skip or cut mark(s) were left out by the plugin's category or length limits.`);
  parts.push(b.segmentsRefreshed
    ? 'Jellyfin segments refreshed.'
    : 'Jellyfin segments did not refresh yet; they update on the next media segment scan.');
  parts.push(type === 'Unknown'
    ? 'Wholphin ignores Unknown segments: pick another segment type in the Cleanyfin plugin settings.'
    : `In Wholphin, turn on Skip ${PLURAL[type] ?? type} so the TV skips them.`);
  return parts.join(' ');
}
