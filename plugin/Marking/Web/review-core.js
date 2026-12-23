// Pure helpers for the review page, kept free of the DOM so they can be checked on their own.

export const STANDARD_NOTE = 'Standard browser timing (not frame-qualified for zero-leak cuts; ready for best-effort Jellyfin skip segments).';
export const MAX_AUDIO_PREVIEW_MS = 15_000;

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
