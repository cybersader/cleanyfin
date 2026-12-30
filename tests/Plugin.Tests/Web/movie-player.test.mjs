// Tests moviePlayer fallback behavior without a browser: node --test tests/Plugin.Tests/Web/movie-player.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';

function makeVideo({ hls = 'maybe', currentTime = 0, videoWidth = 1280, paused = true, readyState = 2 } = {}) {
  const attrs = new Map();
  const video = Object.assign(new EventTarget(), {
    currentTime,
    videoWidth,
    paused,
    readyState,
    canPlayType: (type) => (type === 'application/vnd.apple.mpegurl' ? hls : ''),
    getAttribute: (k) => attrs.get(k) ?? null,
    removeAttribute: (k) => { attrs.delete(k); },
    load() {},
    play: async () => {},
  });
  Object.defineProperty(video, 'src', {
    get: () => attrs.get('src') ?? '',
    set: (v) => { attrs.set('src', String(v)); },
  });
  return video;
}

function setupGlobals({ vendor = '', fetchImpl }) {
  const store = new Map([['cleanyfin-marking-auth', JSON.stringify({ token: 'tok', userId: '11111111111111111111111111111111', name: 'Parent', device: 'Browser' })]]);
  Object.defineProperty(globalThis, 'location', { value: { href: 'http://jf.test/Cleanyfin/marking/review', pathname: '/Cleanyfin/marking/review' }, configurable: true });
  Object.defineProperty(globalThis, 'navigator', { value: { vendor }, configurable: true });
  Object.defineProperty(globalThis, 'localStorage', {
    value: {
      getItem: (k) => store.get(k) ?? null,
      setItem: (k, v) => { store.set(k, String(v)); },
      removeItem: (k) => { store.delete(k); },
    },
    configurable: true,
  });
  Object.defineProperty(globalThis, 'window', { value: new EventTarget(), configurable: true });
  Object.defineProperty(globalThis, 'fetch', { value: fetchImpl, configurable: true });
}

const settle = async () => { for (let i = 0; i < 10; i++) await new Promise((r) => setImmediate(r)); };

test('falling back to the converted stream keeps the current playback position instead of jumping back to the initial scene', async () => {
  setupGlobals({
    vendor: '',
    fetchImpl: async () => ({
      status: 200,
      text: async () => JSON.stringify({
        MediaSources: [{ SupportsDirectPlay: false, TranscodingUrl: '/videos/item1/main.m3u8?DeviceId=d1&PlaySessionId=p1' }],
      }),
      headers: new Headers(),
    }),
  });
  const { moviePlayer } = await import(`../../../plugin/Marking/Web/common.js?t=${Date.now()}-a`);
  const video = makeVideo({ currentTime: 60, videoWidth: 1280, readyState: 2 });
  const player = moviePlayer(video);

  // Scene 1 opens at 60 s (scenes.js:949); parent switches to Scene 2 at 180 s (pumpSeek sets currentTime and clears S.want),
  // then a mid-file decode/network error triggers convertInstead().
  player.load('item1', 60);
  video.currentTime = 180;
  video.dispatchEvent(new Event('error'));
  await settle();

  assert.equal(video.src, '/videos/item1/main.m3u8?DeviceId=d1&PlaySessionId=p1#t=180.000');

  // An immediate load error before metadata arrives (readyState 0, currentTime 0) still keeps the requested start time.
  const cold = makeVideo({ currentTime: 0, videoWidth: 0, readyState: 0 });
  const coldPlayer = moviePlayer(cold);
  coldPlayer.load('item1', 60);
  cold.dispatchEvent(new Event('error'));
  await settle();
  assert.equal(cold.src, '/videos/item1/main.m3u8?DeviceId=d1&PlaySessionId=p1#t=60.000');
});

test('a converted stream that breaks after it has played is fetched again at the same moment, a few times at most', async () => {
  let asked = 0;
  setupGlobals({
    vendor: 'Apple Computer, Inc.',
    fetchImpl: async (url) => {
      if (/PlaybackInfo/.test(url)) asked++;
      return { status: 200, text: async () => JSON.stringify({ MediaSources: [{ TranscodingUrl: `/videos/item1/main.m3u8?DeviceId=d1&PlaySessionId=p${asked}` }] }), headers: new Headers() };
    },
  });
  const { moviePlayer } = await import(`../../../plugin/Marking/Web/common.js?t=${Date.now()}-b`);
  const video = makeVideo({ currentTime: 0 });
  const player = moviePlayer(video);
  let seen = 0;
  video.addEventListener('error', () => { seen++; });
  player.load('item1', 60);
  await settle();
  for (let i = 1; i <= 6; i++) {
    video.dispatchEvent(new Event('loadeddata'));
    video.currentTime = 100 + i;
    video.dispatchEvent(new Event('error'));
    await settle();
    assert.equal(video.src, `/videos/item1/main.m3u8?DeviceId=d1&PlaySessionId=p${i + 1}#t=${100 + i}.000`);
  }
  assert.deepEqual([seen, player.failure], [0, null]);
  video.dispatchEvent(new Event('loadeddata'));
  video.dispatchEvent(new Event('error'));
  assert.deepEqual([seen, player.failure, asked], [1, 'format', 7]);

  // One that never showed a picture is not asked for again.
  player.load('item1', 60);
  await settle();
  video.dispatchEvent(new Event('error'));
  assert.deepEqual([seen, player.failure, asked], [2, 'format', 8]);
});
