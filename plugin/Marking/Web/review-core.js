// Pure helpers for the review page, kept free of the DOM so they can be checked on their own.

export const STANDARD_NOTE = 'Standard browser timing (not frame-qualified for zero-leak cuts; ready for best-effort Jellyfin skip segments).';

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
