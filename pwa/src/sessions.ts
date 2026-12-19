// Which playback session marks belong to. A token (especially an admin's) can see every
// session on the server, so the page keeps only the signed-in user's playing sessions and,
// when more than one is playing, waits for the person to pick one. Marks must never be
// stamped against whichever TV happens to be listed first.

export interface JfSession {
  Id?: string;
  UserId?: string;
  DeviceName?: string;
  Client?: string;
  LastPlaybackCheckIn?: string;
  NowPlayingItem?: { Id: string; Name: string; RunTimeTicks?: number };
  PlayState?: { PositionTicks?: number; IsPaused?: boolean; MediaSourceId?: string };
}

export type Selection =
  | { kind: 'none' }
  | { kind: 'one'; session: JfSession }
  | { kind: 'choose'; options: JfSession[] };

/** Jellyfin ids come dashed or undashed and in either case. */
export const normId = (id: string | undefined): string => (id ?? '').replace(/-/g, '').toLowerCase();

/** The signed-in user's sessions that are playing something, newest check-in first. */
export function playingFor(sessions: JfSession[], userId: string): JfSession[] {
  const me = normId(userId);
  if (!me) return [];
  return sessions
    .filter((s) => s.NowPlayingItem && normId(s.UserId) === me)
    .sort((a, b) => (Date.parse(b.LastPlaybackCheckIn ?? '') || 0) - (Date.parse(a.LastPlaybackCheckIn ?? '') || 0));
}

/**
 * One playing session is used directly. Several are only used once the person has chosen one
 * (`chosenId`) that is still playing; otherwise the caller must ask. Never picks for them.
 */
export function selectSession(sessions: JfSession[], userId: string, chosenId: string | null): Selection {
  const playing = playingFor(sessions, userId);
  if (playing.length === 0) return { kind: 'none' };
  if (playing.length === 1) return { kind: 'one', session: playing[0] };
  const chosen = chosenId ? playing.find((s) => s.Id === chosenId) : undefined;
  return chosen ? { kind: 'one', session: chosen } : { kind: 'choose', options: playing };
}

/** A label that tells two TVs apart. */
export function sessionLabel(s: JfSession): string {
  const where = [s.DeviceName, s.Client].filter(Boolean).join(' / ') || 'unknown device';
  return `${s.NowPlayingItem?.Name ?? 'nothing'} on ${where}`;
}

/** The submitter typed by the person, or null. There is no shared default identity. */
export function submitterFrom(input: string): string | null {
  const id = input.trim();
  return id.length > 0 && id.length <= 64 ? id : null;
}
