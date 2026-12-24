// Runs the shipped osd.js against a small fake Jellyfin Web page: node --test tests/Plugin.Tests/Web/osd.test.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../../plugin/Marking/Web/osd.js', import.meta.url), 'utf8');
const ITEM = '11111111111111111111111111111111';
const OTHER_ITEM = '22222222222222222222222222222222';
const USER = '33333333333333333333333333333333';
const CHECK_IN = Date.parse('2026-12-24T12:00:00.000Z');

class FakeElement extends EventTarget {
  constructor(found = {}) {
    super();
    this.found = found;
    this.dataset = {};
    this.children = [];
    this.classList = { contains: () => false };
    this.parentElement = null;
  }
  querySelector(selector) {
    return this.found[selector]
      ?? this.children.find((c) => selector === `#${c.id}` || selector === `.${c.className}`)
      ?? null;
  }
  appendChild(child) { child.parentElement = this; this.children.push(child); return child; }
  append(...nodes) { nodes.forEach((n) => this.appendChild(n)); }
  insertBefore(child) { return this.appendChild(child); }
  setAttribute() {}
  removeAttribute() {}
  remove() {}
}

/** Loads osd.js with a playing video. The session reports a position Jellyfin has already advanced since its check-in. */
async function openPlayer({ videoItem = ITEM, currentTime = 7.009, sessionPositionMs = 7170, secondsSinceCheckIn = 5 } = {}) {
  const video = Object.assign(new FakeElement(), {
    currentTime, duration: 25, paused: false, ended: false, muted: false,
    currentSrc: `http://jf.test/Videos/${videoItem}/stream.mp4?Static=true`,
  });
  const page = new FakeElement({ video, '.videoOsdBottom .buttons': new FakeElement() });
  const captures = [];
  const reply = (url, init) => {
    if (url.endsWith('/marking/me')) return { mayMark: true, serverRef: 'home', user: `jf:user:${USER}` };
    if (url.endsWith('/mutes')) return { mutes: [] };
    if (url.includes('Sessions')) {
      return [{
        UserId: USER, DeviceId: 'browser', LastPlaybackCheckIn: new Date(CHECK_IN).toISOString(),
        NowPlayingItem: { Id: ITEM, Name: 'Movie', RunTimeTicks: 25 * 1e7 },
        PlayState: { PositionTicks: sessionPositionMs * 1e4, IsPaused: false },
      }];
    }
    captures.push(JSON.parse(init.body));
    return {};
  };
  const window = Object.assign(new EventTarget(), {
    setTimeout: () => 0, clearTimeout() {}, setInterval: () => 0, clearInterval() {},
    requestAnimationFrame: (fn) => setImmediate(fn),
    ApiClient: {
      accessToken: () => 'token', getCurrentUserId: () => USER, deviceId: () => 'browser',
      getUrl: (path) => `http://jf.test/${path}`,
    },
  });
  const document = Object.assign(new EventTarget(), {
    body: new FakeElement(), fullscreenElement: null,
    getElementById: (id) => (id === 'videoOsdPage' ? page : null),
    querySelector: () => video,
    createElement: () => new FakeElement(),
    createElementNS: () => new FakeElement(),
  });
  vm.runInNewContext(source, {
    window, document, Element: FakeElement, URLSearchParams,
    MutationObserver: class { observe() {} },
    fetch: async (url, init) => ({
      status: 200,
      text: async () => JSON.stringify(reply(url, init)),
      headers: new Headers({ Date: new Date(CHECK_IN + secondsSinceCheckIn * 1000).toUTCString() }),
    }),
  });
  const settle = async () => { for (let i = 0; i < 20; i++) await new Promise((done) => setImmediate(done)); };
  await settle();
  const press = async (key) => {
    window.dispatchEvent(Object.assign(new Event('keydown', { cancelable: true }), { key, shiftKey: true }));
    await settle();
  };
  return { video, captures, press };
}

test('Shift+M stamps the player position, not the session position plus check-in age', async () => {
  const { captures, press } = await openPlayer();
  await press('M');
  assert.equal(captures.length, 1);
  assert.equal(captures[0].atMs, 7009);
  assert.deepEqual(captures[0].window, { beforeMs: 5000, afterMs: 1500 });
  assert.equal(captures[0].observed.sessionPositionMs, 7170);
});

test('Shift+S twice stamps both ends of the scene from the player', async () => {
  const { video, captures, press } = await openPlayer();
  await press('S');
  video.currentTime = 10.006;
  await press('S');
  assert.equal(captures.length, 1);
  assert.deepEqual([captures[0].kind, captures[0].atMs, captures[0].endAtMs], ['span', 7009, 10006]);
});

test('without a matching player the session position is used once, with no check-in age added', async () => {
  const { captures, press } = await openPlayer({ videoItem: OTHER_ITEM });
  await press('M');
  assert.equal(captures.length, 1);
  assert.equal(captures[0].atMs, 7170);
  // The search window still widens, because a reported position is less certain than the player's own clock.
  assert.equal(captures[0].window.beforeMs, 10_000);
});
