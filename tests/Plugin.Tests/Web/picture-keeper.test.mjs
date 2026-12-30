// Tests that an old picture never passes for the wanted moment: node --test tests/Plugin.Tests/Web/picture-keeper.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';

Object.defineProperty(globalThis, 'location', { value: { href: 'http://jf.test/Cleanyfin/marking/review', pathname: '/Cleanyfin/marking/review' }, configurable: true });
Object.defineProperty(globalThis, 'navigator', { value: { vendor: '' }, configurable: true });
Object.defineProperty(globalThis, 'localStorage', { value: { getItem: () => null, setItem() {}, removeItem() {} }, configurable: true });
const { pictureKeeper } = await import('../../../plugin/Marking/Web/common.js');

const wait = (ms) => new Promise((r) => setTimeout(r, ms));

/** A video element whose jumps finish only when the test says so. */
function makeVideo() {
  let time = 0;
  const callbacks = [];
  const video = Object.assign(new EventTarget(), {
    jumps: [], seeking: false, paused: true, readyState: 4, duration: 6000,
    requestVideoFrameCallback: (f) => callbacks.push(f),
    fire: (name) => video.dispatchEvent(new Event(name)),
    paint: (mediaTime = time) => { for (const f of callbacks.splice(0)) f(0, { mediaTime }); },
    land: () => { video.seeking = false; video.fire('seeked'); },
  });
  Object.defineProperty(video, 'currentTime', {
    get: () => time,
    set: (t) => { time = t; video.jumps.push(t); video.seeking = true; video.fire('seeking'); },
  });
  return video;
}
const setup = () => { const video = makeVideo(); const player = { dataset: {} }; return { video, player, keeper: pictureKeeper(video, player) }; };

test('a slow jump covers the old picture until the new one is painted', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  assert.equal(player.dataset.behind, '0');
  await wait(300);
  assert.equal(player.dataset.behind, '1');
  video.land();
  assert.equal(player.dataset.behind, '1', 'seeked alone does not mean the picture is there');
  video.paint();
  assert.equal(player.dataset.behind, '0');
});

test('a quick jump never covers the picture', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  await wait(60);
  video.paint();
  video.land();
  await wait(300);
  assert.equal(player.dataset.behind, '0');
});

test('a picture for a moment the finger left long ago stays covered, and the newest moment is loaded next', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  keeper.show(101);
  await wait(20);
  for (const t of [102, 103, 104]) { keeper.show(t); await wait(100); }
  assert.deepEqual(video.jumps, [100]);
  video.paint(); video.land();
  assert.equal(player.dataset.behind, '1');
  assert.deepEqual(video.jumps, [100, 104]);
  video.paint(); video.land();
  assert.equal(player.dataset.behind, '0');
});

test('when the finger rests, a jump still loading is given up for the moment it rests on', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  keeper.show(130);
  await wait(200);
  assert.deepEqual(video.jumps, [100, 130]);
  video.paint(100);
  await wait(100);
  assert.equal(player.dataset.behind, '1', 'the picture given up on does not count');
  video.paint(130); video.land();
  assert.equal(player.dataset.behind, '0');
});

test('jumps made directly on the video are followed', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100); video.paint(); video.land();
  video.currentTime = 500;
  await wait(300);
  assert.equal(player.dataset.behind, '1');
  video.paint(); video.land();
  assert.equal(player.dataset.behind, '0');
});

test('a jump within the frame on screen, and the very end of the movie, do not stay covered', async () => {
  const { video, player, keeper } = setup();
  keeper.show(6000);
  assert.deepEqual(video.jumps, [5999.95]);
  video.land();
  await wait(350);
  assert.equal(player.dataset.behind, '0');
});

test('when another stream takes over while playing, the video is not sent back to the moment last wanted', () => {
  const { video, keeper } = setup();
  keeper.show(100); video.paint(); video.land();
  video.readyState = 0;
  video.fire('emptied');
  video.readyState = 1;
  video.fire('loadedmetadata');
  assert.deepEqual(video.jumps, [100]);
});

test('when another stream takes over during a jump, the wanted moment is asked for again', async () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  video.readyState = 0;
  video.fire('emptied');
  await wait(300);
  assert.equal(player.dataset.behind, '1');
  video.readyState = 1;
  video.fire('loadedmetadata');
  assert.deepEqual(video.jumps, [100, 100]);
  video.paint(); video.land();
  assert.equal(player.dataset.behind, '0');
  keeper.show(200);
  keeper.clear();
  await wait(300);
  assert.equal(player.dataset.behind, '0');
});

/** A keeper on a slow, converted video, with stills that arrive when the test says so. */
function setupStills() {
  const video = makeVideo();
  const drawn = [];
  const canvas = { getContext: () => ({ drawImage: (b) => drawn.push(b.t) }) };
  const player = { dataset: {}, querySelector: () => canvas };
  const asked = [];
  globalThis.createImageBitmap = async (blob) => ({ ...blob, width: 16, height: 9, close() {} });
  const getStill = (t) => new Promise((resolve) => asked.push({ t, give: (ok = true) => { resolve(ok ? { t } : null); return wait(5); } }));
  return { video, player, drawn, asked, keeper: pictureKeeper(video, player, { getStill, converted: () => true }) };
}

test('on a converted video a still of the wanted moment comes first, and the video follows once the finger rests', async () => {
  const { video, player, drawn, asked, keeper } = setupStills();
  keeper.show(100);
  assert.deepEqual(asked.map((a) => a.t), [100]);
  await asked[0].give();
  assert.deepEqual([player.dataset.behind, player.dataset.still, drawn.at(-1)], ['1', '1', 100]);
  assert.deepEqual(video.jumps, []);
  await wait(450);
  assert.deepEqual(video.jumps, [100]);
  video.paint(); video.land();
  assert.equal(player.dataset.behind, '0');
});

test('a still the finger has left long ago is not shown, and the newest moment is asked for next', async () => {
  const { player, asked, keeper } = setupStills();
  keeper.show(100);
  keeper.show(140);
  await wait(300);
  await asked[0].give();
  assert.equal(player.dataset.still, '0');
  assert.equal(player.dataset.behind, '1');
  assert.deepEqual(asked.map((a) => a.t), [100, 140]);
  await asked[1].give();
  assert.equal(player.dataset.still, '1');
});

test('a still that cannot be made leaves the cover up and is not asked for again', async () => {
  const { video, player, asked, keeper } = setupStills();
  keeper.show(100);
  await asked[0].give(false);
  await wait(450);
  assert.deepEqual([player.dataset.behind, player.dataset.still, asked.length], ['1', '0', 1]);
  assert.deepEqual(video.jumps, [100]);
});

test('Play right after a drag starts at the wanted moment, without waiting for the still', () => {
  const { video, keeper } = setupStills();
  keeper.show(100);
  assert.deepEqual(video.jumps, []);
  video.fire('play');
  assert.deepEqual(video.jumps, [100]);
});

test('jumps within the frame on screen, or to the same moment again, never cover it or wait for a new picture', () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  video.paint(100); video.land();
  keeper.show(100.02);
  video.land();
  assert.equal(player.dataset.behind, '0');
  keeper.show(100.02);
  keeper.show(140);
  assert.deepEqual(video.jumps, [100, 100.02, 140], 'the next jump goes out at once');
});

test('after playing on, going back to the frame shown before counts as a new picture', () => {
  const { video, player, keeper } = setup();
  keeper.show(100);
  video.paint(100); video.land();
  video.fire('play');
  video.fire('pause');
  keeper.show(100.01);
  video.land();
  keeper.show(300);
  assert.deepEqual(video.jumps, [100, 100.01], 'still waiting for the picture of 100.01');
});
