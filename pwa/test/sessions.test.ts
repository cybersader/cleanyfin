import { describe, expect, test } from 'bun:test';
import { readFileSync } from 'node:fs';
import { playingFor, selectSession, sessionLabel, type JfSession } from '../src/sessions';

const me = '3b1c0000-0000-0000-0000-000000000001';
const other = '9f9f0000000000000000000000000002';

const tv = (id: string, userId: string, name: string, checkIn: string): JfSession => ({
  Id: id,
  UserId: userId,
  DeviceName: `TV ${id}`,
  Client: 'Android TV',
  LastPlaybackCheckIn: checkIn,
  NowPlayingItem: { Id: `item-${id}`, Name: name, RunTimeTicks: 72_000_000_000 },
  PlayState: { PositionTicks: 10_000_000, IsPaused: false },
});

const livingRoom = tv('living', me, 'Film A', '2026-12-18T20:00:00Z');
const bedroom = tv('bedroom', me.replace(/-/g, '').toUpperCase(), 'Film B', '2026-12-18T20:00:05Z');
const neighbour = tv('admin-view', other, 'Film C', '2026-12-18T20:00:09Z');
const idle: JfSession = { Id: 'idle', UserId: me };

describe('session selection (C-11)', () => {
  test('two playing sessions: no automatic selection, the person is asked', () => {
    const sel = selectSession([livingRoom, bedroom], me, null);
    expect(sel.kind).toBe('choose');
    if (sel.kind !== 'choose') throw new Error('unreachable');
    expect(sel.options.map((s) => s.Id).sort()).toEqual(['bedroom', 'living']);
    // Each choice names both the title and the device, so the person can tell the TVs apart.
    expect(sel.options.map(sessionLabel)).toContain('Film A on TV living / Android TV');
  });

  test('an explicit choice is honoured, and a stale choice asks again', () => {
    const chosen = selectSession([livingRoom, bedroom], me, 'living');
    expect(chosen).toEqual({ kind: 'one', session: livingRoom });
    expect(selectSession([livingRoom, bedroom], me, 'gone').kind).toBe('choose');
  });

  test("only the signed-in user's sessions count, whatever the token can see", () => {
    expect(playingFor([neighbour, livingRoom, idle], me)).toEqual([livingRoom]);
    expect(selectSession([neighbour, livingRoom, idle], me, null)).toEqual({ kind: 'one', session: livingRoom });
    expect(selectSession([neighbour], me, null)).toEqual({ kind: 'none' });
    // A choice of somebody else's session is not a way around the filter.
    expect(selectSession([neighbour, livingRoom, bedroom], me, 'admin-view').kind).toBe('choose');
    expect(selectSession([neighbour, livingRoom], '', null)).toEqual({ kind: 'none' });
  });
});

describe('submitter (C-11)', () => {
  test("there is no shared 'anonymous' default and no typed submitter id", () => {
    const main = readFileSync(new URL('../src/main.ts', import.meta.url), 'utf8');
    const html = readFileSync(new URL('../index.html', import.meta.url), 'utf8');
    expect(main).not.toContain("'anonymous'");
    // Identity is the signing key (test/signing.test.ts): the only id shown is read-only.
    expect(html).not.toContain('id="submitterId"');
    expect(html).toMatch(/<input id="keyId"[^>]*readonly/);
  });
});
