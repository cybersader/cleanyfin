// The review page's rules without a browser: node --test tests/Plugin.Tests/Web/scenes-core.test.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import {
  CATEGORY_LABELS, MAIN_CATEGORIES, MORE_CATEGORIES, blockedNote, buildScenes, canAct, clock, cutNeedsTools, cutsFrom, exactValues, fileNote, finderNote,
  fitView, growView, handleInset, howLong, knownMarks, listHeading, mergeCuts, moveEnd, movieNote, needsSaving, nextToCheck,
  pressRange, previewPlan, previewStep, problem, reachable, sceneNote, settled, snap, tally, titleOf, toFraction, toMs,
  turnOffWarning, turnOnLabel, turnedOnMessage,
} from '../../../plugin/Marking/Web/scenes-core.js';

const press = (ref, atMs, more = {}) => ({ ref, atMs, kind: 'point', category: 'sex_nudity', window: { beforeMs: 5000, afterMs: 1500 }, ...more });
const mark = (ref, state, from, more = {}) => ({
  ref, rev: 1, state, startMs: 10_000, endMs: 19_000, boundsSource: 'reviewer', category: 'nudity', severity: 2, action: 'skip',
  provenance: { from: from ? [from] : [] }, fileChanged: false, turnedOn: null, ...more,
});
const detail = (captures, marks = [], more = {}) => ({ item: { runtimeMs: 7_200_000 }, binding: { durationMs: 7_200_000 }, captures, marks, ...more });

test('times read the way a person says them', () => {
  assert.equal(clock(3_919_500), '1:05:19');
  assert.equal(clock(3_919_500, true), '1:05:19.5');
  assert.equal(clock(59_960, true), '1:00.0');
  assert.equal(clock(7_200), '0:07');
  assert.equal(clock(64_958), '1:05');
  assert.equal(clock(-3000), '0:00');
  assert.equal(howLong(6300), '6.3 seconds');
  assert.equal(howLong(1000), '1.0 second');
  assert.equal(howLong(9100, false), '9 seconds');
  assert.equal(howLong(300, false), '1 second');
  assert.equal(howLong(72_000), '1 minute 12 seconds');
  assert.equal(howLong(120_000), '2 minutes');
  assert.equal(titleOf({ name: 'Pilot', seriesName: 'A Show', season: 1, episode: 2 }), 'A Show, season 1 episode 2: Pilot');
});

test('a press that became a mark is one scene, in movie order', () => {
  const scenes = buildScenes(detail([press('cap:b', 60_000), press('cap:a', 20_000)], [mark('mark:1', 'accepted', 'cap:a')]));
  assert.deepEqual(scenes.map((s) => [s.id, s.state, s.atMs]), [['cap:a', 'approved', 10_000], ['cap:b', 'check', 60_000]]);
  assert.equal(sceneNote(scenes[0]), 'Nudity, 9 seconds');
  assert.equal(sceneNote(scenes[1]), 'Sex or nudity');
  assert.equal(scenes[1].category, 'nudity');
  assert.equal(scenes[1].severity, 2);
});

test('a rough draft still reads as a press, and two marks from one press keep separate ids', () => {
  const [rough] = buildScenes(detail([press('cap:a', 60_000)], [mark('mark:1', 'proposed', 'cap:a', { boundsSource: 'capture-window', category: null, severity: null, action: null, startMs: 1, endMs: 2 })]));
  assert.deepEqual([rough.state, rough.startMs, rough.endMs, rough.atMs, rough.severity, rough.action], ['check', 55_000, 61_500, 60_000, 2, 'skip']);
  const two = buildScenes(detail([press('cap:a', 20_000)], [mark('mark:1', 'accepted', 'cap:a'), mark('mark:2', 'proposed', 'cap:a', { startMs: 30_000, endMs: 31_000 })]));
  assert.deepEqual(two.map((s) => s.id), ['cap:a', 'mark:2']);
});

test('a dropped scene stays as "Not used" until something newer stands for the same press', () => {
  const dropped = mark('mark:1', 'rejected', 'cap:a');
  assert.deepEqual(buildScenes(detail([press('cap:a', 20_000)], [dropped])).map((s) => s.state), ['unused']);
  assert.deepEqual(buildScenes(detail([press('cap:a', 20_000)], [dropped, mark('mark:2', 'proposed', 'cap:a')])).map((s) => [s.mark.ref, s.state]), [['mark:2', 'check']]);
  // Dropped twice: only the latest is shown.
  assert.deepEqual(buildScenes(detail([press('cap:a', 20_000)], [dropped, mark('mark:2', 'rejected', 'cap:a')])).map((s) => s.mark.ref), ['mark:2']);
});

test('turned on, changed since, and still on the TV are told apart', () => {
  const d = detail([], [
    mark('mark:on', 'accepted', null, { turnedOn: 'current' }),
    mark('mark:edited', 'accepted', null, { turnedOn: 'older', startMs: 11_000 }),
    mark('mark:gone', 'withdrawn', null, { turnedOn: 'current', startMs: 12_000 }),
    mark('mark:open', 'proposed', null, { turnedOn: 'older', startMs: 13_000 }),
  ]);
  const s = buildScenes(d);
  assert.deepEqual(s.map((x) => [x.state, x.behind]), [['on', false], ['approved', true], ['unused', true], ['check', true]]);
  assert.match(sceneNote(s[1]), /changed since it was turned on/);
  assert.match(sceneNote(s[2]), /still on the TV for now/);
  const t = tally(s, d);
  assert.deepEqual([t.toCheck, t.turnOn, t.again, t.turnOff, t.onButUnchecked, t.on], [1, 1, 1, 1, 1, 1]);
  // The one waiting for a check goes off as well, and the page says so before the tap.
  assert.equal(turnOnLabel(t), 'Turn on 1 and turn off 2');
  assert.match(turnOffWarning(t), /1 scene is on now but has a newer version to check.*turns it off until you approve/);
});

test('a replaced file sends its scenes back to be checked, but only once the new file is known', () => {
  const marks = [mark('mark:1', 'accepted', 'cap:a', { fileChanged: true, turnedOn: 'current' })];
  assert.deepEqual(buildScenes(detail([press('cap:a', 20_000)], marks)).map((s) => [s.state, s.replaced]), [['check', true]]);
  assert.deepEqual(buildScenes(detail([press('cap:a', 20_000)], marks, { binding: null })).map((s) => [s.state, s.replaced]), [['on', false]]);
  // Once it is checked again, the new mark stands for the press and the leftover keeps its own row.
  const both = buildScenes(detail([press('cap:a', 20_000)], [...marks, mark('mark:2', 'accepted', 'cap:a')]));
  assert.deepEqual(both.map((s) => [s.id, s.mark.ref]).sort(), [['cap:a', 'mark:2'], ['mark:1', 'mark:1']]);
});

test('two old marks from one press both stay in sight until each is decided', () => {
  const old = (ref, startMs) => mark(ref, 'accepted', 'cap:a', { fileChanged: true, turnedOn: 'current', startMs });
  const refs = (marks) => buildScenes(detail([press('cap:a', 20_000)], marks)).map((s) => s.mark.ref).sort();
  // One old mark waits behind its new version; of two, neither may vanish.
  assert.deepEqual(refs([old('mark:1', 10_000), mark('mark:new', 'proposed', 'cap:a')]), ['mark:new']);
  assert.deepEqual(refs([old('mark:1', 10_000), old('mark:2', 15_000), mark('mark:new', 'proposed', 'cap:a')]), ['mark:1', 'mark:2', 'mark:new']);
});

test('nothing is offered to turn on while a scene of the replaced file is open, even one out of sight', () => {
  const d = detail([press('cap:a', 20_000)], [
    mark('mark:1', 'accepted', 'cap:a', { fileChanged: true }), mark('mark:new', 'proposed', 'cap:a'), mark('mark:ok', 'accepted', null),
  ]);
  const t = tally(buildScenes(d), d);
  assert.deepEqual([t.turnOn, t.blocked, turnOnLabel(t)], [1, true, '']);
  assert.match(blockedNote(t), /file was replaced/);
  const after = detail(d.captures, [{ ...d.marks[0], state: 'withdrawn' }, { ...d.marks[1], state: 'accepted' }, d.marks[2]]);
  assert.equal(turnOnLabel(tally(buildScenes(after), after)), 'Turn on 2 approved skips');
  assert.equal(blockedNote(tally(buildScenes(after), after)), null);
});

test('headings and the bottom bar say what is left', () => {
  const t = (more) => ({ toCheck: 0, turnOn: 0, turnOff: 0, on: 0, onlySkips: true, ...more });
  assert.equal(listHeading(t({ toCheck: 3 }), 4).head, '3 scenes to check');
  assert.equal(listHeading(t({ toCheck: 1 }), 1).head, '1 scene to check');
  assert.match(listHeading(t({ turnOn: 2 }), 2).sub, /turn them on/);
  assert.match(listHeading(t({}), 0).head, /No scenes/);
  assert.equal(turnOnLabel(t({ turnOn: 3 })), 'Turn on 3 approved skips');
  assert.equal(turnOnLabel(t({ turnOn: 1 })), 'Turn on 1 approved skip');
  assert.equal(turnOnLabel(t({ turnOn: 2, onlySkips: false })), 'Turn on 2 approved scenes');
  assert.equal(turnOnLabel(t({ turnOff: 1 })), 'Turn off 1 dropped scene');
  assert.equal(turnOnLabel(t({})), '');
  assert.equal(movieNote({ toCheck: 3, waiting: 1 }), '3 to check');
  assert.equal(movieNote({ toCheck: 0, waiting: 1 }), 'Not turned on yet');
  assert.equal(movieNote({ toCheck: 0, waiting: 0 }), 'All checked');
});

test('the next scene is the next one to check, wrapping once', () => {
  const scenes = [['a', 'check'], ['b', 'on'], ['c', 'check'], ['d', 'unused']].map(([id, state]) => ({ id, state }));
  const me = { user: 'me', mayReview: true, selfApproval: true };
  assert.equal(nextToCheck(scenes, 'a', me), 'c');
  assert.equal(nextToCheck(scenes, 'c', me), 'a');
  assert.equal(nextToCheck([{ id: 'a', state: 'check' }], 'a', me), null);
});

test('a person is only sent on to scenes they can take further', () => {
  const by = (id, who, more = {}) => ({ id, state: 'check', refined: true, mark: { provenance: { by: who }, editedBy: who, ...more } });
  const parent = { user: 'parent', mayReview: true, selfApproval: false };
  const kid = { user: 'kid', mayReview: false, mayMark: true, selfApproval: false };
  const press = { id: 'press', state: 'check', mark: null };
  assert.equal(canAct(by('a', 'parent'), parent), false);
  assert.equal(canAct(by('a', 'parent'), { ...parent, selfApproval: true }), true);
  assert.equal(canAct(by('b', 'kid'), parent), true);
  assert.equal(canAct(by('b', 'kid', { editedBy: 'parent' }), parent), false);
  assert.equal(canAct({ ...by('c', 'parent'), refined: false }, parent), true); // a rough one can still be saved
  assert.equal(canAct({ ...by('c', 'parent'), replaced: true }, parent), true);
  assert.equal(canAct(press, kid), true);
  assert.equal(canAct(by('d', 'kid'), kid), false);
  // Two scenes this parent saved themselves: no going round between them.
  assert.equal(nextToCheck([by('a', 'parent'), by('b', 'parent')], 'a', parent), null);
  assert.equal(nextToCheck([by('a', 'parent'), by('b', 'parent'), press], 'a', parent), 'press');
});

test('a dropped mark counts as still on even when another mark stands for its press', () => {
  const d = detail([press('cap:a', 20_000)], [mark('mark:1', 'withdrawn', 'cap:a', { turnedOn: 'current' }), mark('mark:2', 'accepted', 'cap:a', { turnedOn: 'current' })]);
  const scenes = buildScenes(d);
  assert.equal(scenes.length, 1);
  assert.deepEqual([tally(scenes, d).turnOff, turnOnLabel(tally(scenes, d))], [1, 'Turn off 1 dropped scene']);
  // Withdrawn because the scene was approved again on the new file: nothing left to turn off.
  const redone = detail([press('cap:a', 20_000)], [mark('mark:1', 'withdrawn', 'cap:a', { turnedOn: 'current', fileChanged: true }), mark('mark:2', 'accepted', 'cap:a')]);
  assert.equal(turnOnLabel(tally(buildScenes(redone), redone)), 'Turn on 1 approved skip');
});

test('the marks a decision was based on are named exactly', () => {
  const d = detail([press('cap:a', 1), press('cap:b', 2)], [mark('mark:1', 'rejected', 'cap:a'), mark('mark:2', 'proposed', 'cap:b')]);
  assert.deepEqual(knownMarks(d, 'cap:a'), [{ ref: 'mark:1', rev: 1, state: 'rejected' }]);
  assert.deepEqual(knownMarks(d, 'cap:c'), []);
});

test('a scene placed again on the new file hides the old one until that is approved', () => {
  const old = mark('mark:old', 'accepted', 'cap:a', { fileChanged: true, turnedOn: 'current' });
  const rows = (m) => buildScenes(detail([press('cap:a', 20_000)], [old, m])).map((s) => s.mark.ref);
  assert.deepEqual(rows(mark('mark:new', 'proposed', 'cap:a')), ['mark:new']);
  // Dropped again: the old one still needs a decision, so it is back.
  assert.deepEqual(rows(mark('mark:new', 'rejected', 'cap:a')), ['mark:old']);
});

test('an exact cut keeps its times unless Tools sets them', () => {
  const [s] = buildScenes(detail([], [mark('mark:1', 'accepted', null, { action: 'cut' })]));
  const v = { startMs: s.startMs, endMs: s.endMs, category: s.category, severity: s.severity, action: 'cut' };
  assert.equal(cutNeedsTools(s, v), false);
  assert.equal(cutNeedsTools(s, { ...v, severity: 3 }), false);
  assert.equal(cutNeedsTools(s, { ...v, endMs: v.endMs + 100 }), true);
  assert.equal(cutNeedsTools(s, { ...v, endMs: v.endMs + 100, action: 'skip' }), false);
  assert.equal(cutNeedsTools({ ...s, replaced: true }, v), true);
});

test('a press on a filtered copy never lends its time to the movie', () => {
  const filtered = press('cap:f', 60_000, { clock: { kind: 'filtered', planRev: 'plan:1' } });
  const [bare] = buildScenes(detail([filtered]));
  assert.deepEqual([bare.unplaced, bare.pressMs, bare.state, canAct(bare, { mayReview: true })], [true, null, 'check', false]);
  assert.match(sceneNote(bare), /filtered copy/);
  // Mapped by the server into a rough mark: that mark's times count, not the raw press.
  const [rough] = buildScenes(detail([filtered], [mark('mark:1', 'proposed', 'cap:f', { boundsSource: 'capture-window', startMs: 90_000, endMs: 96_500 })]));
  assert.deepEqual([rough.unplaced, rough.pressMs, rough.startMs, rough.endMs, rough.atMs], [false, null, 90_000, 96_500, 90_000]);
  assert.equal(buildScenes(detail([press('cap:s', 60_000, { clock: { kind: 'source' } })]))[0].pressMs, 60_000);
});

test('only real changes are saved, and a household label goes with its category', () => {
  const [s] = buildScenes(detail([], [mark('mark:1', 'accepted', null, { subcategory: 'household:x', severity: 0, action: 'cut' })]));
  const same = { startMs: s.startMs, endMs: s.endMs, category: s.category, severity: s.severity, action: s.action };
  assert.deepEqual([same.severity, same.action], [0, 'cut']);
  assert.equal(needsSaving(s, same), false);
  assert.equal(needsSaving(s, { ...same, endMs: s.endMs + 100 }), true);
  assert.equal(exactValues(s, same).subcategory, 'household:x');
  assert.equal('subcategory' in exactValues(s, { ...same, category: 'violence' }), false);
  assert.equal(needsSaving(buildScenes(detail([press('cap:a', 60_000)]))[0], same), true);
});

test('a fresh press starts from the server window, within the movie', () => {
  assert.deepEqual(pressRange(press('c', 60_000)), { startMs: 55_000, endMs: 61_500 });
  assert.deepEqual(pressRange(press('c', 2000)), { startMs: 0, endMs: 3500 });
  assert.deepEqual(pressRange(press('c', 60_000, { kind: 'span', endAtMs: 90_000 })), { startMs: 55_000, endMs: 91_500 });
  assert.deepEqual(pressRange(press('c', 59_500), 60_000), { startMs: 54_500, endMs: 60_000 });
  assert.equal(pressRange(press('c', 900_000, { window: { beforeMs: 600_000, afterMs: 1500 } })).startMs, 840_000);
});

test('the view fits closely around the scene, with room beside both handles and a nearby press in sight', () => {
  // A fresh press: 6.5 s with 3 s on each side, about three times finer under a thumb than a fixed 30 s.
  assert.deepEqual(fitView({ startMs: 55_000, endMs: 61_500, pressMs: 60_000 }), { a: 52_000, b: 64_500 });
  // Longer scenes keep a quarter of their length on each side.
  assert.deepEqual(fitView({ startMs: 100_000, endMs: 200_000, pressMs: 150_000 }), { a: 75_000, b: 225_000 });
  // The press stays in sight when it is near, and does not squeeze the scene when it is not.
  const near = fitView({ startMs: 50_000, endMs: 52_000, pressMs: 60_000 });
  assert.ok(near.b > 60_000);
  assert.deepEqual(fitView({ startMs: 10_000, endMs: 12_000, pressMs: 300_000 }), { a: 7000, b: 15_000 });
  // On an 344 px strip a settled handle's 44 px touch area begins at least 32 px from the edge of the screen.
  for (const [startMs, endMs] of [[0, 300], [0, 6500], [70_000, 76_500], [100_000, 700_000]]) {
    const v = fitView({ startMs, endMs });
    assert.ok(8 + toFraction(v, startMs) * 344 - 31 >= 32, `${startMs}-${endMs}`);
    assert.ok(8 + (1 - toFraction(v, endMs)) * 344 - 31 >= 32, `${startMs}-${endMs}`);
    assert.ok(reachable(v, startMs, endMs));
  }
  const v = fitView({ startMs: 3_914_000, endMs: 3_919_500 });
  assert.equal(Math.round(toMs(v, toFraction(v, 3_915_000))), 3_915_000);
});

test('growing one side keeps the other handle, and stops just past the ends of the movie', () => {
  let v = { a: 100_000, b: 130_000 };
  for (let i = 0; i < 200; i++) v = growView(v, -1, 5000);
  assert.ok(v.b === 130_000 && v.a < 0 && toFraction(v, 0) < 0.16 && toFraction(v, 0) > 0.05);
  v = { a: 100_000, b: 130_000 };
  for (let i = 0; i < 2000; i++) v = growView(v, 1, 5000, 7_200_000);
  assert.equal(v.a, 100_000);
  assert.ok(v.b - v.a <= 20 * 60_000);
  // A view that already begins before the movie never jumps back.
  assert.equal(growView({ a: -3000, b: 6000 }, -1, 50).a, -3000);
});

test('a drag that ends with room around the handles leaves the strip alone', () => {
  const view = { a: 0, b: 20_000 };
  const after = (startMs, endMs) => settled(view, fitView({ startMs, endMs }), startMs, endMs);
  assert.equal(after(4000, 14_000), true);
  assert.equal(after(1000, 14_000), false); // the start is too near the edge to take hold of again
  assert.equal(after(9000, 11_000), false); // a short scene lost in a wide strip
  assert.equal(reachable(view, 4000, 19_000), false);
});

test('an end never crosses the other or leaves the movie', () => {
  const sel = { startMs: 10_000, endMs: 12_000 };
  assert.deepEqual(moveEnd('start', 99_000, sel), { startMs: 11_900, endMs: 12_000 });
  assert.deepEqual(moveEnd('start', -5, sel), { startMs: 0, endMs: 12_000 });
  assert.deepEqual(moveEnd('end', 0, sel), { startMs: 10_000, endMs: 10_100 });
  assert.deepEqual(moveEnd('end', 99_000, sel, 60_000), { startMs: 10_000, endMs: 60_000 });
  // A short (<100 ms) mark at the start of the movie (e.g. a 2-frame flash from Tools) must never produce a negative startMs.
  assert.deepEqual(moveEnd('start', 0, { startMs: 0, endMs: 80 }, 60_000), { startMs: 0, endMs: 80 });
});

test('handles snap to a cut within 10 px and pull free beyond it', () => {
  const cuts = [31_406, 55_605];
  assert.equal(snap(32_300, cuts, 100), 31_406);
  assert.equal(snap(32_500, cuts, 100), 32_500);
  assert.equal(snap(40_049, cuts, 100), 40_000);
  assert.equal(snap(1040, [1000, 1050], 100), 1050);
});

test('touch areas are 44 px and never cover each other', () => {
  for (const px of [0, 1, 5, 12, 26, 60, 300]) {
    const inset = handleInset(px);
    assert.ok(inset * 2 <= px, `${px}px`);
    assert.ok(inset >= 0 && inset <= 13);
  }
});

test('only shots that begin on a camera cut give ticks', () => {
  assert.deepEqual(cutsFrom([{ startMs: 0, cutStart: false }, { startMs: 5000, cutStart: true }, { startMs: 10_000, cutStart: false }, { startMs: 9 }]), [5000]);
  assert.deepEqual(cutsFrom(null), []);
  assert.deepEqual(mergeCuts([3, 1], [2, 3]), [1, 2, 3]);
});

test('a preview plays up to the scene, jumps or stays silent, and stops', () => {
  const skip = previewPlan({ startMs: 10_000, endMs: 15_000, action: 'skip' });
  assert.deepEqual([6999, 7000, 9999, 10_000, 14_999, 15_000, 18_000].map((t) => previewStep(skip, t)), ['play', 'play', 'play', 'jump', 'jump', 'play', 'stop']);
  assert.equal(previewStep(previewPlan({ startMs: 10_000, endMs: 15_000, action: 'mute' }), 12_000), 'silent');
  for (const [action, step] of [['cut', 'jump'], ['mark', 'play']]) assert.equal(previewStep(previewPlan({ startMs: 10_000, endMs: 15_000, action }), 12_000), step);
  assert.deepEqual([previewPlan({ startMs: 1000, endMs: 9000 }, 10_000).fromMs, previewPlan({ startMs: 1000, endMs: 9000 }, 10_000).toMs], [0, 10_000]);
});

test('no search warning is lost in the shorter wording', () => {
  const model = (more) => finderNote({ basis: 'model', found: true, startMs: 1, endMs: 2, sentStills: 9, ...more }, 'nudity');
  assert.match(model({}), /9 stills.*Check both ends/);
  assert.match(model({ estimatedStart: true }), /start is an estimate/);
  assert.match(model({ estimatedEnd: true }), /end is an estimate/);
  assert.match(model({ estimatedStart: true, estimatedEnd: true }), /Both ends are estimates/);
  assert.match(model({ mayContinueBefore: true }), /may start earlier/);
  assert.match(model({ mayContinueAfter: true }), /may go on longer/);
  assert.match(model({ mayContinueBefore: true, mayContinueAfter: true }), /before and after/);
  assert.match(model({ uncertain: true }), /could not judge/);
  assert.match(model({ stoppedEarly: true }), /ran out of time/);
  const miss = finderNote({ basis: 'model', found: false, sentStills: 3, uncertain: true, mayContinueBefore: true }, 'nudity');
  assert.match(miss, /3 stills.*nothing was changed.*could not judge.*ran out of stills/);
  const cuts = (more, c) => finderNote({ basis: 'cuts', found: true, startMs: 1, endMs: 2, ...more }, c);
  assert.match(cuts({}, 'nudity'), /only the shot around your press.*may be longer.*picture model in Tools/);
  assert.match(cuts({}, null), /Choose what it is first/);
  assert.match(cuts({}, 'profanity'), /cannot show bad language/);
  assert.match(cuts({ mayContinueBefore: true }, 'nudity'), /start is where the search stopped/);
  assert.match(cuts({ mayContinueAfter: true }, 'nudity'), /end is where the search stopped/);
  assert.match(cuts({ found: false }, 'nudity'), /nothing was changed/);
});

test('turning on says what happened, and what has not happened yet', () => {
  const on = (more, extra) => turnedOnMessage({ annotations: 3, emittedSkipSegments: 3, notNativelySkippable: 0, segmentType: 'Commercial', segmentsRefreshed: true, ...more }, extra);
  assert.match(on({}), /3 skips are turned on.*Skip Commercials/);
  assert.match(on({ annotations: 1, emittedSkipSegments: 1 }), /1 skip is turned on/);
  assert.match(on({ segmentsRefreshed: false }), /not picked up the change yet.*next media segment scan/);
  assert.match(on({ segmentType: 'Unknown' }), /ignores the segment type/);
  assert.match(on({ emittedSkipSegments: 2, notNativelySkippable: 1, emittedMutes: 1 }), /1 scene is muted, not skipped/);
  // A mute the settings leave out is not called muted.
  const leftOut = on({ emittedSkipSegments: 2, notNativelySkippable: 1, emittedMutes: 0, notes: 0 });
  assert.match(leftOut, /1 scene was left out by the category/);
  assert.doesNotMatch(leftOut, /muted, not skipped/);
  assert.match(on({ emittedSkipSegments: 2, notes: 1 }), /1 scene is a note only/);
  assert.match(on({ emittedSkipSegments: 2 }), /1 scene was left out/);
  assert.match(on({}, { dropped: 1 }), /off until you approve/);
  assert.match(on({ annotations: 0, emittedSkipSegments: 0 }), /Nothing in this movie is skipped/);
});

test('the file check and every refusal say what to do', () => {
  assert.equal(fileNote({ binding: {} }), null);
  assert.match(fileNote({ binding: null, edition: { state: 'verifying', bytesDone: 41, bytesTotal: 100 } }).text, /41% done/);
  assert.equal(fileNote({ binding: null, edition: { state: 'refused' } }).busy, false);
  assert.match(fileNote({ binding: null, bindingRefusal: 'BindingMismatch', edition: { state: 'refused' } }).text, /Scan the library/);
  assert.equal(listHeading({ toCheck: 0, turnOn: 0, turnOff: 0, on: 2 }, 2, false).sub, '');
  assert.match(problem({ status: 409, refusal: 'StaleRevision' }), /newest version/);
  assert.match(problem({ status: 409, refusal: 'NotProposed' }), /newest version/);
  assert.match(problem(null, 'turn on the skips'), /Could not reach Jellyfin to turn on the skips/);
  assert.match(problem({ status: 500 }), /error 500/);
});

test('the page uses plain words and keeps the look rules', () => {
  const read = (f) => readFileSync(new URL(`../../../plugin/Marking/Web/${f}`, import.meta.url), 'utf8');
  assert.deepEqual([...MAIN_CATEGORIES, ...MORE_CATEGORIES].sort(), Object.keys(CATEGORY_LABELS).sort());
  const html = read('scenes.html');
  const visible = html.replace(/<!--[\s\S]*?-->/g, '').replace(/<(script|template)[\s\S]*?<\/\1>/g, '').replace(/<[^>]+>/g, ' ');
  assert.doesNotMatch(visible, /\b(captures?|marks|bounds|proposed|rev|publish(ed)?|snapshot|frame-qualified)\b/i);
  for (const f of ['scenes.html', 'scenes.js', 'scenes-core.js', 'scenes.css', 'tools.html', 'tools.js']) assert.doesNotMatch(read(f), /[·•∙]/, f);
  assert.doesNotMatch(read('scenes.css'), /text-transform:\s*uppercase/);
  assert.match(read('scenes.css'), /prefers-reduced-motion/);
  assert.doesNotMatch(html + read('tools.html'), /<details|<summary| style=/);
});
