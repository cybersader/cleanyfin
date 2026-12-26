// The review page: movies with something to check, the scenes of one movie, and one scene to trim and approve.
// The address bar holds where you are (?item=…&scene=…), so Back, reload and links from the TV all work.
import { $, loginForm, marking, markingBlob, session, signOut, streamUrl } from './common.js';
import {
  CATEGORY_LABELS, MAIN_CATEGORIES, MORE_CATEGORIES, STATE_LABELS, blockedNote, buildScenes, canAct, clock, cutNeedsTools, cutsFrom,
  exactValues, fileNote, finderNote, fitView, growView, handleInset, HANDLE_PX, howLong, knownMarks, listHeading, mergeCuts,
  moveEnd, movieNote, needsSaving, nextToCheck, previewPlan, previewStep, problem, reachable, sceneNote, settled, snap,
  tally, titleOf, toFraction, toMs, turnOffWarning, turnOnLabel, turnedOnMessage,
} from './scenes-core.js';
import { auditionWindow, edgeFinderConfirmMessage, formatEdgeFinderRefusal, isEdgePictureCategory } from './tools-core.js';

const video = $('video');
const wide = window.matchMedia('(min-width: 900px)');
const S = {
  me: null, view: 'start', gen: 0, movies: [],
  itemId: null, detail: null, scenes: [], poll: null, pollWait: 0, stayOnList: false,
  // The open scene: its id, the scene as loaded, the values on screen, the trimmer's view and the end last touched.
  cur: null, lastSceneId: null, busy: false, undo: null, moreOpen: false,
  cuts: [], cutsState: 'none', cutsAbort: null, cutsCache: new Map(),
  find: null, consent: null,
  videoItem: null, noVideo: false, want: null, drag: null, preview: null, sound: null,
  handoff: null, handoffGen: 0, needsListBehind: false,
};
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A marking call that answers { status: 0 } when Jellyfin cannot be reached, and asks for a sign-in when it ended. */
async function api(path, options) {
  try {
    const res = await marking(path, options);
    if (res.status === 401) signInAgain();
    return res;
  } catch (err) {
    if (err?.name === 'AbortError') throw err;
    return { status: 0, body: null, refusal: null };
  }
}

/** The sign-in ended. The next person here may be someone else, so nothing of this one's is kept or shown. */
function signInAgain() {
  S.gen++;
  S.handoffGen++;
  leaveScene();
  closeItem();
  Object.assign(S, { movies: [], handoff: null, needsListBehind: false });
  for (const id of ['movieList', 'sceneList']) $(id).replaceChildren();
  for (const id of ['moviesSub', 'listTitle', 'listHead', 'listSub', 'listFile', 'sceneHead', 'who']) $(id).textContent = '';
  document.title = 'Cleanyfin: check scenes';
  show('start');
  for (const el of document.querySelectorAll('[data-needs-login]')) el.hidden = true;
  $('handoffBanner').hidden = true;
  $('login').hidden = false;
  $('loginStatus').textContent = 'Your sign-in has ended. Sign in again to carry on.';
  S.me = null;
}

// ---------------- where we are ----------------

function here() {
  const p = new URLSearchParams(location.search);
  return { item: p.get('item'), scene: p.get('scene'), at: p.has('at') ? Number(p.get('at')) : NaN, capture: p.get('capture') };
}

function address(item, scene) {
  const u = new URL(location.href);
  u.search = '';
  u.hash = '';
  if (item) u.searchParams.set('item', item);
  if (scene) u.searchParams.set('scene', scene);
  return u;
}

function go(item, scene, how = 'push') {
  const was = history.state ?? {};
  const depth = was.depth ?? 0;
  const next = how === 'push' ? { depth: depth + 1, list: Boolean(scene) && S.view === 'list' } : { depth, list: Boolean(scene) && Boolean(was.list) };
  history[how === 'push' ? 'pushState' : 'replaceState'](next, '', address(item, scene));
  return open();
}

const toList = () => (history.state?.list ? history.back() : void go(S.itemId, null, 'replace'));
const toMovies = () => (history.state?.depth === 1 ? history.back() : void go(null, null, 'replace'));

/**
 * A link from the TV opens a scene directly, with no list behind it. Browsers skip history entries a page adds on its
 * own, so the list is put behind the scene at the person's first tap or key, and Back then goes to the list.
 */
function putListBehind() {
  if (!S.needsListBehind) return;
  S.needsListBehind = false;
  if (!S.cur || history.state?.list) return;
  const depth = history.state?.depth ?? 0;
  const at = location.href;
  history.replaceState({ depth }, '', address(S.itemId, null));
  history.pushState({ depth: depth + 1, list: true }, '', at);
}
for (const ev of ['click', 'keydown']) document.addEventListener(ev, putListBehind, true);

/** The screens still show the last movie until the next one is read; meanwhile nothing on them can be used. */
const freeze = (on) => { for (const id of ['listView', 'sceneView']) $(id).inert = on; };

function show(view) {
  S.view = view;
  freeze(false);
  document.body.dataset.view = view;
  $('messageView').hidden = view !== 'message';
  $('moviesView').hidden = view !== 'movies';
  $('listView').hidden = !(view === 'list' || (view === 'scene' && wide.matches));
  $('sceneView').hidden = view !== 'scene';
  $('idleView').hidden = !(view === 'list' && wide.matches);
}

function message(head, text, retry = null) {
  leaveScene();
  $('messageHead').textContent = head;
  $('messageText').textContent = text;
  $('messageBtn').hidden = !retry;
  $('messageBtn').onclick = retry;
  show('message');
}

/** Draws whatever the address says. Runs on load, on Back and Forward, and after every step inside the page. */
async function open() {
  if (!S.me?.mayMark) return;
  const gen = ++S.gen;
  const { item, scene } = here();
  if (S.cur && (S.cur.id !== scene || S.itemId !== item)) leaveScene();
  if (!item) {
    closeItem();
    if (!(await loadMovies(gen))) return;
    show('movies');
    document.title = 'Cleanyfin: check scenes';
    return;
  }
  // Also when an earlier tap on this movie is still loading it: that one gives way to this one.
  if (S.itemId !== item || !S.detail) {
    closeItem();
    S.itemId = item;
    if (!(await loadItem())) return;
    if (gen !== S.gen) return;
  }
  const chosen = scene ? S.scenes.find((s) => s.id === scene) : null;
  if (scene && !chosen) return void go(item, null, 'replace');
  const stay = S.stayOnList;
  S.stayOnList = false;
  if (!scene && wide.matches && !stay) {
    const first = S.scenes.find((s) => canAct(s, S.me));
    if (first) return void go(item, first.id, 'replace');
  }
  if (chosen && chosen.unplaced) {
    await go(item, null, 'replace');
    say('list', UNPLACED);
  } else if (chosen) openScene(chosen);
  else {
    show('list');
    renderList();
    document.title = `Cleanyfin: ${titleOf(S.detail.item)}`;
    const row = S.lastSceneId && $('sceneList').querySelector(`[data-id="${CSS.escape(S.lastSceneId)}"]`);
    if (row) row.focus({ preventScroll: true }); else $('listHead').focus({ preventScroll: true });
  }
}

window.addEventListener('popstate', () => void open());
wide.addEventListener('change', () => {
  if (!['list', 'scene'].includes(S.view)) return;
  show(S.view);
  if (!S.cur) return;
  S.needsListBehind = !history.state?.list && !wide.matches;
  drawTrim();
});

// ---------------- movies ----------------

async function loadMovies(gen) {
  const res = await api('items');
  if (gen !== S.gen) return false;
  if (res.status !== 200) {
    message('The movies could not be loaded', problem(res, 'load your movies'), () => void open());
    return false;
  }
  S.movies = res.body?.items ?? [];
  $('moviesSub').textContent = S.movies.length
    ? 'Pick a movie to check the scenes you marked.'
    : 'No scenes yet. Press your Cleanyfin button on the TV remote during a movie, or open Mark on your phone while the movie plays.';
  $('movieList').replaceChildren(...S.movies.map((it) => row({
    id: it.itemId, main: titleOf(it), note: movieDetail(it), state: it.toCheck > 0 ? 'check' : it.waiting > 0 ? 'waiting' : 'on',
    says: movieNote(it), onPick: () => void go(it.itemId, null),
  })));
  return true;
}

function movieDetail(it) {
  if (!it.lastPressAtUnix) return '';
  const day = new Date(it.lastPressAtUnix * 1000);
  const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(day).setHours(0, 0, 0, 0)) / 86_400_000);
  const when = days <= 0 ? 'today' : days === 1 ? 'yesterday' : day.toLocaleDateString(undefined, { month: 'long', day: 'numeric', ...(days > 300 ? { year: 'numeric' } : {}) });
  return `Marked ${when}`;
}

function row({ id, main, note, state, says, onPick, current = false }) {
  const li = $('rowTemplate').content.firstElementChild.cloneNode(true);
  const btn = li.querySelector('.row');
  btn.dataset.id = id;
  btn.dataset.state = state;
  if (current) btn.setAttribute('aria-current', 'true');
  btn.querySelector('strong').textContent = main;
  btn.querySelector('em').textContent = note;
  btn.querySelector('.row-state > span').textContent = says;
  btn.addEventListener('click', onPick);
  return li;
}

// ---------------- the scenes of one movie ----------------

function closeItem() {
  clearTimeout(S.poll);
  freeze(true);
  Object.assign(S, { itemId: null, detail: null, scenes: [], undo: null, lastSceneId: null });
  S.cutsCache.clear();
  say('list', '');
  unloadVideo();
}

const UNPLACED = 'This press was made while watching a filtered copy, so its time in the movie is not known here. Place it in the Editor in Tools.';

/** Looks again while the file check runs: every 2 seconds, less often when Jellyfin does not answer, never while hidden. */
function pollFile(failed = false) {
  clearTimeout(S.poll);
  if (!S.itemId || document.visibilityState !== 'visible' || !fileNote(S.detail)?.busy) return;
  S.pollWait = failed ? Math.min(60_000, Math.max(2000, S.pollWait) * 2) : 2000;
  S.poll = setTimeout(() => void refresh(), S.pollWait);
}

/** Reads the title again. Keeps what is on screen in the open scene unless someone else changed that scene. */
async function loadItem({ quiet = false } = {}) {
  const itemId = S.itemId;
  if (!itemId) return false;
  const res = await api(`items/${itemId}`);
  if (S.itemId !== itemId) return false;
  if (res.status !== 200) {
    if (quiet) return false;
    message('This movie could not be opened', problem(res, 'open this movie'), () => void open());
    S.itemId = null;
    return false;
  }
  S.detail = res.body;
  S.scenes = buildScenes(res.body);
  pollFile();
  return true;
}

async function refresh() {
  if (!S.itemId || !S.me) return;
  const itemId = S.itemId;
  // Never under a moving finger or a running save; look again shortly instead.
  if (S.busy || S.drag) return pollFile();
  const read = await loadItem({ quiet: true });
  if (S.itemId !== itemId) return;
  if (!read) return pollFile(true);
  if (S.busy || S.drag) return;
  renderList();
  if (S.cur) {
    const now = S.scenes.find((s) => s.id === S.cur.id);
    const file = fileRev();
    // The times on screen belong to the file they were chosen on. If that file was replaced, they are not carried over.
    if (S.cur.file && file && S.cur.file !== file) return void (await showNewest(S.cur, STALE));
    if (file && !S.cur.file) {
      S.cur.file = file;
      keepDraft();
    }
    if (now && markStamp(now) === markStamp(S.cur.scene)) Object.assign(S.cur, asShown(now));
    drawScene();
  }
}

const durationMs = () => S.detail?.binding?.durationMs || S.detail?.item?.runtimeMs || null;

function renderList() {
  if (!S.detail) return;
  const t = tally(S.scenes, S.detail);
  const { head, sub } = listHeading(t, S.scenes.length, Boolean(S.detail.binding));
  const mine = S.scenes.filter((s) => s.state === 'check').every((s) => s.press?.author === S.me.user);
  $('listTitle').textContent = titleOf(S.detail.item);
  $('listHead').textContent = head;
  $('listSub').textContent = sub ?? (t.toCheck === 1
    ? mine ? 'You pressed the button at this moment.' : 'This moment was marked during the movie.'
    : mine ? 'You pressed the button at these moments.' : 'These moments were marked during the movie.');
  const label = S.me.mayReview && S.detail.binding ? turnOnLabel(t) : '';
  if (label && turnOffWarning(t)) $('listSub').textContent += ` ${turnOffWarning(t)}`;
  if (S.me.mayReview && blockedNote(t)) $('listSub').textContent += ` ${blockedNote(t)}`;
  const file = fileNote(S.detail);
  $('listFile').hidden = !file;
  $('listFile').textContent = file?.text ?? '';
  const focused = $('sceneList').contains(document.activeElement) ? document.activeElement.dataset.id : null;
  const itemId = S.itemId;
  $('sceneList').replaceChildren(...S.scenes.map((s) => {
    const li = row({
      id: s.id, main: s.unplaced ? 'Time not known' : clock(s.atMs), note: sceneNote(s), state: s.state, says: STATE_LABELS[s.state], current: S.cur?.id === s.id,
      // Beside an open scene the list switches scenes in place, so Back still leaves the movie in one step.
      onPick: () => (S.itemId !== itemId ? null : s.unplaced ? say('list', UNPLACED) : void go(itemId, s.id, S.view === 'scene' ? 'replace' : 'push')),
    });
    if (s.state === 'unused' && S.me.mayReview) {
      const shown = asShown(s);
      const undo = document.createElement('button');
      undo.type = 'button';
      undo.className = 'row-undo';
      undo.textContent = 'Undo';
      undo.setAttribute('aria-label', `Undo, use the scene at ${clock(s.atMs)} again`);
      undo.addEventListener('click', () => void undoDrop({ itemId, ...shown }));
      li.append(undo);
    }
    return li;
  }));
  if (focused) $('sceneList').querySelector(`[data-id="${CSS.escape(focused)}"]`)?.focus({ preventScroll: true });
  $('turnOn').hidden = !label;
  $('turnOn').dataset.item = S.itemId;
  if (!S.busy) $('turnOn').textContent = label;
  $('turnOn').disabled = S.busy;
  $('idleView').querySelector('h2').textContent = t.toCheck || !S.scenes.length ? 'Pick a scene' : 'Every scene is checked';
  $('idleView').querySelector('p').textContent = t.toCheck ? 'Choose one on the left to trim and approve it.'
    : label ? 'Turn them on with the button on the left, or choose a scene to change it.' : 'Choose a scene on the left to change it.';
  drawFeet();
}

/** One line of news in the bottom bar of the list or the scene, with Undo when it can be taken back. */
function say(where, text, tone = '', undo = null) {
  const el = $(where === 'list' ? 'listStatus' : 'sceneStatus');
  el.textContent = text;
  el.dataset.tone = tone;
  if (undo) S.undo = { ...undo, where };
  else if (S.undo?.where === where) S.undo = null;
  drawFeet();
}

function drawFeet() {
  $('listUndo').hidden = S.undo?.where !== 'list';
  $('sceneUndo').hidden = S.undo?.where !== 'scene';
  $('listFoot').hidden = !$('listStatus').textContent && $('turnOn').hidden;
}

function setBusy(on) {
  S.busy = on;
  for (const el of document.querySelectorAll('#listUndo, #sceneUndo, .row-undo, #turnOn')) el.disabled = on;
  if (S.cur) drawDecision();
}

async function turnOn() {
  const itemId = $('turnOn').dataset.item;
  // The button belongs to the movie it was drawn for.
  if (S.busy || !itemId || itemId !== S.itemId) return;
  const before = tally(S.scenes, S.detail);
  setBusy(true);
  $('turnOn').textContent = 'Turning on…';
  say('list', '');
  const res = await api(`items/${itemId}/publish`, { method: 'POST', body: {} });
  const ok = res.status === 200;
  if (S.itemId === itemId) await loadItem({ quiet: true });
  setBusy(false);
  // The list may be another movie's by now, drawn while this ran: its button needs its own words back.
  renderList();
  if (S.itemId !== itemId) return;
  if (ok) say('list', turnedOnMessage(res.body, { dropped: before.onButUnchecked }), 'good');
  else say('list', problem(res, 'turn on the skips'), 'bad');
}

// ---------------- one scene ----------------

const DRAFTS = 'cleanyfin-review:';
const draftKey = (id, itemId = S.itemId) => `${DRAFTS}${S.me?.user}:${itemId}:${id}`;
const original = (s) => ({ startMs: s.startMs, endMs: s.endMs, category: s.category, severity: s.severity, action: s.action });
/** The movie file as it is now, or null while it is being checked. */
const fileRev = () => S.detail?.binding?.bindingRev ?? null;
const markStamp = (s) => (s.mark ? `${s.mark.ref}@${s.mark.rev}:${s.mark.state}` : 'press');
/**
 * A scene together with the marks its press had when it was drawn. A later read in the background may know more; a decision
 * made on this screen must not claim the person had seen that.
 */
const asShown = (scene) => ({ scene, known: scene.press ? knownMarks(S.detail, scene.press.ref) : [] });
/** What a kept trim was made on: the mark as it was, or the press together with the file its times were chosen in. */
const stamp = (s, file = fileRev()) => (s.mark && !s.replaced ? markStamp(s) : `${markStamp(s)} on ${file}`);

/** Trims survive a reload, in this tab only, until the scene is decided or someone else changes it. */
function keepDraft() {
  const { scene, v } = S.cur;
  try {
    if (JSON.stringify(v) === JSON.stringify(original(scene))) sessionStorage.removeItem(draftKey(scene.id));
    else sessionStorage.setItem(draftKey(scene.id), JSON.stringify({ stamp: stamp(scene, S.cur.file), v }));
  } catch { /* private mode: the trim simply does not survive a reload */ }
}
function readDraft(scene) {
  try {
    const d = JSON.parse(sessionStorage.getItem(draftKey(scene.id)) ?? 'null');
    return d?.stamp === stamp(scene) && Number.isFinite(d.v?.startMs) && d.v.endMs > d.v.startMs ? d.v : null;
  } catch { return null; }
}
const dropDraft = (id, itemId) => { try { sessionStorage.removeItem(draftKey(id, itemId)); } catch { /* nothing was kept */ } };
/** Forgets kept trims: everyone's, or everyone's but one person's. */
function dropDrafts(exceptUser = null) {
  try {
    for (const k of Object.keys(sessionStorage)) if (k.startsWith(DRAFTS) && !(exceptUser && k.startsWith(`${DRAFTS}${exceptUser}:`))) sessionStorage.removeItem(k);
  } catch { /* nothing was kept */ }
}

function canEdit(s = S.cur?.scene) {
  if (!s || !S.me) return false;
  return S.me.mayReview || !s.mark || (s.mark.state === 'proposed' && s.mark.provenance?.by === S.me.user);
}

/** What the gold button does here: approve, save for someone else to approve, or simply move on. */
function decision() {
  const { scene, v } = S.cur;
  const changed = needsSaving(scene, v) || scene.replaced;
  const m = scene.mark;
  if (!canEdit()) return 'next';
  const mayApprove = S.me.mayReview && (S.me.selfApproval !== false || (!changed && m && m.provenance?.by !== S.me.user && m.editedBy !== S.me.user));
  if (!changed && ['approved', 'on'].includes(scene.state)) return 'done';
  if (mayApprove) return 'approve';
  return changed ? 'save' : 'next';
}

function openScene(scene) {
  if (S.cur?.id === scene.id) { show('scene'); renderList(); return; }
  const v = readDraft(scene) ?? original(scene);
  S.cur = { itemId: S.itemId, id: scene.id, v, file: fileRev(), last: 'start', view: null, ...asShown(scene) };
  S.lastSceneId = scene.id;
  S.moreOpen = false;
  S.needsListBehind = !history.state?.list && !wide.matches;
  say('list', '');
  $('findStatus').textContent = '';
  $('whatError').textContent = '';
  closeConsent();
  refit(false);
  show('scene');
  $('sceneView').querySelector('.work').scrollTop = 0;
  renderList();
  drawScene();
  loadVideo();
  seek(v.startMs);
  if (canEdit(scene)) void loadCuts(scene);
  $('sceneHead').focus({ preventScroll: true });
  $('sceneList').querySelector('[aria-current]')?.scrollIntoView({ block: 'nearest' });
}

function leaveScene() {
  if (!S.cur) return;
  stopCuts();
  stopFind();
  stopPreview();
  stopSound();
  video.pause();
  endDrag();
  S.cur = null;
  S.cuts = [];
  S.cutsState = 'none';
  $('sceneStatus').textContent = '';
}

const anchorMs = (s) => s.pressMs ?? Math.round((s.startMs + s.endMs) / 2);

function drawScene() {
  const { scene } = S.cur;
  const i = S.scenes.findIndex((s) => s.id === scene.id);
  $('sceneHead').textContent = S.scenes.length > 1 ? `Scene ${i + 1} of ${S.scenes.length}` : `Scene at ${clock(scene.atMs)}`;
  document.title = `Cleanyfin: scene at ${clock(scene.atMs)}`;
  drawTrim();
  drawChoices();
  drawDecision();
}

function chip(text, pressed, onPick, attrs = {}) {
  const b = document.createElement('button');
  b.type = 'button';
  b.textContent = text;
  if (pressed != null) b.setAttribute('aria-pressed', String(pressed));
  for (const [k, val] of Object.entries(attrs)) b.setAttribute(k, val);
  b.disabled = !canEdit();
  b.addEventListener('click', onPick);
  return b;
}

/** Redraws a chip group without losing the keyboard's place in it. */
function fill(group, chips) {
  const at = [...group.children].indexOf(document.activeElement);
  const was = at >= 0 ? document.activeElement.textContent : null;
  group.replaceChildren(...chips);
  if (was) ([...group.children].find((b) => b.textContent === was) ?? group.children[Math.min(at, group.children.length - 1)])?.focus();
}

function choose(change) {
  Object.assign(S.cur.v, change);
  if ('category' in change) {
    $('whatError').textContent = '';
    closeConsent();
  }
  say('scene', '');
  keepDraft();
  drawTrim();
  drawChoices();
  drawDecision();
}

function drawChoices() {
  const { v, scene } = S.cur;
  const shown = [...MAIN_CATEGORIES, ...(S.moreOpen ? MORE_CATEGORIES : MORE_CATEGORIES.filter((c) => c === v.category))];
  fill($('what'), [
    ...shown.map((c) => chip(CATEGORY_LABELS[c], v.category === c, () => choose({ category: c }))),
    chip(S.moreOpen ? 'Fewer' : 'More', null, () => { S.moreOpen = !S.moreOpen; drawChoices(); }, { 'aria-expanded': String(S.moreOpen) }),
  ]);
  $('what').lastElementChild.disabled = false;
  // Values this page does not offer stay visible on a scene that already has them, so nothing changes silently.
  const strong = [[1, 'Mild'], [2, 'Strong'], [3, 'Extreme']];
  if (scene.severity === 0) strong.unshift([0, 'Not rated']);
  fill($('strong'), strong.map(([n, text]) => chip(text, v.severity === n, () => choose({ severity: n }))));
  const acts = [['skip', 'Skip it'], ['mute', 'Mute the sound']];
  if (scene.action === 'cut') acts.push(['cut', 'Cut it out exactly']);
  if (scene.action === 'mark') acts.push(['mark', 'Only note it']);
  fill($('doWhat'), acts.map(([a, text]) => chip(text, v.action === a, () => choose({ action: a }))));
}

function drawDecision() {
  const { scene } = S.cur;
  const what = decision();
  const next = nextToCheck(S.scenes, scene.id, S.me);
  const file = fileNote(S.detail);
  const approve = $('approveBtn');
  approve.textContent = S.busy ? 'Saving…' : {
    approve: ['approved', 'on'].includes(scene.state) ? 'Approve changes' : next ? 'Approve and next' : 'Approve',
    save: 'Save for approval', next: next ? 'Next scene' : 'Back to scenes', done: 'Done',
  }[what];
  // Beside the list there is one gold button: this one while the scene needs a decision, else the list's.
  document.body.dataset.gold = ['approve', 'save'].includes(what) ? 'scene' : 'list';
  approve.disabled = S.busy || (Boolean(file) && ['approve', 'save'].includes(what));
  const drop = $('dropBtn');
  drop.hidden = !S.me.mayReview || scene.state === 'unused';
  drop.disabled = S.busy || (Boolean(file) && !scene.mark);
  $('decide').dataset.only = drop.hidden ? '1' : '0';
  $('findBtn').disabled = !canEdit() || (S.busy && !S.find);
  $('trim').dataset.locked = canEdit() ? '0' : '1';
  const standing = file?.text ?? (!canEdit() ? 'Someone else marked this scene, so only a household reviewer can change it.'
    : what === 'next' ? 'You saved this one, so someone else has to approve it.'
      : scene.replaced ? 'The movie file was replaced after this was approved. Check the start and end again.' : '');
  if (standing && (!$('sceneStatus').textContent || $('sceneStatus').dataset.tone === 'standing')) say('scene', standing, 'standing');
  else if (!standing && $('sceneStatus').dataset.tone === 'standing') say('scene', '');
}

// ---------------- approve, drop, undo ----------------

/** Moves on after a decision: the next scene this person can check, or the list when none is left. */
async function moveOn(cur, text, undo = null) {
  const next = nextToCheck(S.scenes, cur.id, S.me);
  const left = S.scenes.filter((s) => canAct(s, S.me)).length;
  if (next) {
    await go(cur.itemId, next, 'replace');
    if (S.cur?.id === next) say('scene', `${text} ${left === 1 ? 'This is the last one to check.' : `${left} left to check.`}`, 'good', undo);
    return;
  }
  const news = () => { if (S.itemId === cur.itemId && !S.cur) { renderList(); say('list', text, 'good', undo); } };
  if (history.state?.list) {
    // Back is what a person expects after the last scene, and it leaves no stale scene in the history.
    window.addEventListener('popstate', () => setTimeout(news, 0), { once: true });
    history.back();
  } else {
    await go(cur.itemId, null, 'replace');
    news();
  }
}

/** Someone else changed the scene first: show theirs, keep nothing of ours, and say so. */
async function showNewest(cur, res) {
  dropDraft(cur.id, cur.itemId);
  const read = await loadItem({ quiet: true });
  // The person may have gone elsewhere while the newest version was read; then it is not pushed in front of them.
  if (S.cur !== cur) return;
  if (!read) return say('scene', problem(res), 'bad');
  const why = cur.file && fileRev() && cur.file !== fileRev() ? { status: 409, refusal: 'FileReplaced' } : res;
  const now = S.scenes.find((s) => s.id === cur.id);
  leaveScene();
  if (now) openScene(now); else await go(cur.itemId, null, 'replace');
  if (S.itemId === cur.itemId) say(S.cur ? 'scene' : 'list', problem(why), 'bad');
}

/** The answer came after the person left the scene: bring the page up to date, and only speak up if it did not work. */
async function finishAway(cur, ok, res, doing) {
  if (ok) dropDraft(cur.id, cur.itemId);
  setBusy(false);
  if (S.itemId !== cur.itemId) return renderList();
  await refresh();
  if (!ok && S.itemId === cur.itemId) say(S.cur ? 'scene' : 'list', `The scene at ${clock(cur.scene.atMs)} was not ${doing}. ${problem(res)}`, 'bad');
}

const STALE = { status: 409, refusal: 'StaleRevision' };
const isStale = (res) => res.status === 409 && ['StaleRevision', 'NotProposed'].includes(res.refusal);
const markPath = (ref, verb = '') => `marks/${encodeURIComponent(ref)}${verb && `/${verb}`}`;
const post = (path, body) => api(path, { method: 'POST', body });
/** Saves new values over exactly the version this page showed. Dropping a mark keeps its revision, so its state counts too. */
const put = (m, exact) => api(markPath(m.ref), { method: 'PUT', body: { rev: m.rev, expectedState: m.state, ...exact } });
/** Makes a mark from a press, on the file and next to the marks this page knows. The server refuses if either changed. */
const place = (press, known, file, exact) => post('marks', {
  captureRef: press.ref, knownMarks: known, ...(file ? { expectedBindingRev: file } : {}), ...(exact ? { exact } : {}),
});

async function approve() {
  if (S.busy || !S.cur || S.cur.itemId !== S.itemId) return;
  const cur = S.cur;
  const what = decision();
  const { scene, v, id } = cur;
  if (what === 'done') return toList();
  if (what === 'next') {
    const next = nextToCheck(S.scenes, id, S.me);
    return next ? void go(cur.itemId, next, 'replace') : toList();
  }
  if (!v.category) {
    $('whatError').textContent = 'Choose what it is first.';
    $('what').scrollIntoView({ block: 'center' });
    $('what').firstElementChild.focus({ preventScroll: true });
    return;
  }
  if (scene.replaced && !scene.press) {
    say('scene', 'This scene came from a subtitle scan or an import of the old file. Choose "Not this one", then scan or import again in Tools.', 'bad');
    return;
  }
  if (cutNeedsTools(scene, v)) {
    say('scene', 'This scene is cut out exactly, and exact cuts can only get new times in Tools. To use these times here, choose "Skip it".', 'bad');
    return;
  }
  stopFind();
  stopPreview();
  stopSound();
  setBusy(true);
  say('scene', '');
  let res = { status: 200, body: scene.mark };
  const exact = exactValues(scene, v);
  if (!scene.mark || scene.replaced) res = await place(scene.press, cur.known, cur.file, exact);
  else if (needsSaving(scene, v) || scene.state === 'unused') res = await put(scene.mark, exact);
  const saved = res.status === 200 || res.status === 201 ? res.body : null;
  // Exactly the revision that was just saved, or the one on screen, is approved: never a newer one from elsewhere. The
  // server withdraws the mark named here, from the file that was replaced, in the same step.
  const replaces = scene.replaced ? { replaces: scene.mark.ref } : {};
  if (saved && what === 'approve') res = await post(markPath(saved.ref, 'accept'), { rev: saved.rev, ...replaces });
  const ok = Boolean(saved) && (what !== 'approve' || res.status === 200);
  if (S.cur !== cur) return finishAway(cur, ok, res, what === 'approve' ? 'approved' : 'saved');
  if (isStale(res)) { setBusy(false); return showNewest(cur, res); }
  if (saved) {
    dropDraft(id, cur.itemId);
    await loadItem({ quiet: true });
    if (S.cur !== cur) return finishAway(cur, ok, res, 'approved');
  }
  setBusy(false);
  if (ok) return moveOn(cur, what === 'approve' ? 'Approved.' : 'Saved. A household reviewer still has to approve it.');
  if (saved) {
    // Saved but not approved: carry on from the saved version, with the reason.
    const now = S.scenes.find((s) => s.mark?.ref === saved.ref) ?? S.scenes.find((s) => s.id === id);
    if (now) Object.assign(cur, asShown(now), { v: original(now) });
    renderList();
    drawScene();
  }
  say('scene', problem(res, 'approve this scene'), 'bad');
}

async function drop() {
  if (S.busy || !S.cur || S.cur.itemId !== S.itemId) return;
  const cur = S.cur;
  const { scene, id, known } = cur;
  stopFind();
  stopPreview();
  stopSound();
  setBusy(true);
  say('scene', '');
  let mark = scene.mark;
  let res = { status: 200 };
  if (!mark) {
    // A bare press has nothing to turn down yet, so it becomes a rough mark first and that is what is turned down.
    res = await place(scene.press, known, null);
    mark = res.status === 201 ? res.body : null;
  }
  if (mark) res = await post(markPath(mark.ref, mark.state === 'accepted' ? 'withdraw' : 'reject'), { rev: mark.rev });
  const ok = res.status === 200;
  if (S.cur !== cur) return finishAway(cur, ok, res, 'dropped');
  if (isStale(res)) { setBusy(false); return showNewest(cur, res); }
  if (ok) dropDraft(id, cur.itemId);
  await loadItem({ quiet: true });
  if (S.cur !== cur) return finishAway(cur, ok, res, 'dropped');
  setBusy(false);
  if (!ok) {
    const now = S.scenes.find((s) => s.id === id);
    if (now) Object.assign(cur, asShown(now));
    renderList();
    drawScene();
    return say('scene', problem(res, 'drop this scene'), 'bad');
  }
  // Undo acts on this very mark, as it is now. Its row may be gone, or stand for another mark from the same press.
  const gone = { ...mark, state: mark.state === 'accepted' ? 'withdrawn' : 'rejected' };
  const undo = {
    itemId: cur.itemId, scene: { ...scene, mark: gone },
    known: [...known.filter((k) => k.ref !== gone.ref), { ref: gone.ref, rev: gone.rev, state: gone.state }],
  };
  await moveOn(cur, `The scene at ${clock(scene.atMs)} will not be used.`, undo);
}

/** Puts a dropped scene back as it was: to check, or approved if it had been approved. */
async function undoDrop(undo) {
  const m = undo?.scene.mark;
  if (S.busy || !m || undo.itemId !== S.itemId) return;
  const { scene, itemId, known } = undo;
  setBusy(true);
  let res;
  if (scene.refined && m.category) {
    res = await put(m, exactValues(scene, original(scene)));
    if (res.status === 200 && m.state === 'withdrawn') res = await post(markPath(m.ref, 'accept'), { rev: res.body.rev });
  } else {
    res = await place(scene.press, known, null);
  }
  if (S.itemId === itemId) await loadItem({ quiet: true });
  setBusy(false);
  renderList();
  if (S.itemId !== itemId) return;
  const ok = res.status === 200 || res.status === 201;
  if (S.cur) {
    const now = S.scenes.find((s) => s.id === S.cur.id);
    if (now && markStamp(now) !== markStamp(S.cur.scene)) { leaveScene(); openScene(now); } else drawScene();
  }
  const text = ok ? `The scene at ${clock(scene.atMs)} is back${m.state === 'withdrawn' ? ' and approved' : ' in the list to check'}.`
    : isStale(res) ? `Someone changed the scene at ${clock(scene.atMs)} since you dropped it, so it was left as it is.` : problem(res, 'bring this scene back');
  say(S.cur ? 'scene' : 'list', text, ok ? 'good' : 'bad');
}

// ---------------- trimmer ----------------

const trim = $('trim');
const ends = { start: $('handleStart'), end: $('handleEnd') };
const valueOf = (which) => S.cur.v[which === 'start' ? 'startMs' : 'endMs'];

const fitted = () => fitView({ startMs: S.cur.v.startMs, endMs: S.cur.v.endMs, pressMs: S.cur.scene.pressMs });

function refit(settle = true) {
  S.cur.view = fitted();
  if (!settle) return;
  trim.dataset.settle = '1';
  setTimeout(() => { trim.dataset.settle = '0'; }, 220);
}

function drawTrim() {
  const { v, view, scene, last } = S.cur;
  const at = (ms) => `${toFraction(view, ms) * 100}%`;
  const width = trim.clientWidth || 1;
  $('sel').style.left = at(v.startMs);
  $('sel').style.width = `${((v.endMs - v.startMs) / (view.b - view.a)) * 100}%`;
  const inset = `${handleInset(((v.endMs - v.startMs) / (view.b - view.a)) * width)}px`;
  for (const which of ['start', 'end']) {
    const h = ends[which];
    h.style.left = at(valueOf(which));
    h.style.setProperty('--in', inset);
    h.setAttribute('aria-valuemin', '0');
    h.setAttribute('aria-valuemax', String(Math.round((durationMs() ?? view.b) / 100) / 10));
    h.setAttribute('aria-valuenow', String(Math.round(valueOf(which) / 100) / 10));
    h.setAttribute('aria-valuetext', clock(valueOf(which), true));
    h.setAttribute('aria-disabled', String(!canEdit()));
  }
  $('cuts').replaceChildren(...S.cuts.filter((c) => c > view.a && c < view.b).map((c) => {
    const tick = document.createElement('div');
    tick.className = 'cut';
    tick.style.left = at(c);
    return tick;
  }));
  // The parts of the strip that lie before or after the movie.
  $('offStart').style.width = `${Math.max(0, toFraction(view, 0)) * 100}%`;
  $('offEnd').style.width = `${durationMs() ? Math.max(0, 1 - toFraction(view, durationMs())) * 100 : 0}%`;
  const press = scene.pressMs;
  const inView = press != null && press >= view.a && press <= view.b;
  $('pressLine').hidden = !inView;
  if (inView) $('pressLine').style.left = at(press);
  $('pressNote').textContent = press == null ? '' : inView ? 'Dashed line: your press' : `Your press: ${clock(press)}`;
  $('viewFrom').textContent = clock(view.a);
  $('viewTo').textContent = clock(Math.min(view.b, durationMs() ?? view.b));
  const verb = { mute: 'Mutes', mark: 'Notes' }[v.action] ?? 'Skips';
  $('sayHead').textContent = `${verb} ${howLong(v.endMs - v.startMs)}`;
  $('sayText').textContent = `${clock(v.startMs, true)} to ${clock(v.endMs, true)}`;
  $('hint').textContent = !canEdit() ? '' : S.cutsState === 'loading' ? 'Drag the gold handles. Finding camera cuts…'
    : S.cuts.length ? 'Drag the gold handles. They snap to camera cuts.' : 'Drag the gold handles.';
  $('nudge').hidden = !canEdit();
  $('nudgeLabel').textContent = `Move the ${last}`;
  $('earlier').setAttribute('aria-label', `Move the ${last} 0.1 seconds earlier`);
  $('later').setAttribute('aria-label', `Move the ${last} 0.1 seconds later`);
  drawPlayhead();
}

function moveTo(which, ms) {
  Object.assign(S.cur.v, moveEnd(which, ms, S.cur.v, durationMs()));
  S.cur.last = which;
}

/** One end moved by the keyboard or the small buttons: exact, without snapping. */
function nudge(which, byMs) {
  if (!S.cur || !canEdit() || S.busy || S.drag) return;
  stopPreview();
  stopSound();
  video.pause();
  moveTo(which, valueOf(which) + byMs);
  if (!reachable(S.cur.view, S.cur.v.startMs, S.cur.v.endMs)) refit();
  seek(valueOf(which));
  say('scene', '');
  keepDraft();
  drawTrim();
  drawDecision();
}

// Within this distance of either end of the strip a held handle makes the strip show more.
const EDGE_PX = HANDLE_PX + 10;

/** While a finger holds a handle, a phone shows only the video, the strip and the times. Nothing changes size or place. */
const quiet = (on) => { document.body.dataset.dragging = on ? '1' : '0'; };

function endDrag() {
  const d = S.drag;
  S.drag = null;
  quiet(false);
  if (d) cancelAnimationFrame(d.raf);
  return d;
}

function dragStep(t) {
  const d = S.drag;
  if (!d || !S.cur) return;
  const box = trim.getBoundingClientRect();
  const x = d.x - d.grab - box.left;
  // Held at the edge of the strip, the strip shows more of the movie on that side.
  const side = !d.moved ? 0 : x < EDGE_PX ? -1 : x > box.width - EDGE_PX ? 1 : 0;
  if (side && d.t) {
    const { view } = S.cur;
    // Slowly at first, so a cut near the edge can still be met, and faster the further out the finger goes.
    const push = Math.min(1, Math.max(0.08, (side < 0 ? EDGE_PX - x : x - box.width + EDGE_PX) / 16));
    const grown = growView(view, side, (view.b - view.a) * push * Math.min(0.1, (t - d.t) / 1000), durationMs());
    if (grown.a !== view.a || grown.b !== view.b) { S.cur.view = grown; d.grew = true; dragTo(); }
  }
  d.t = t;
  d.raf = requestAnimationFrame(dragStep);
}

function dragTo() {
  const d = S.drag;
  const box = trim.getBoundingClientRect();
  // The handle itself stays on the strip, however far the finger goes.
  const rim = HANDLE_PX / box.width;
  const f = Math.min(1 - rim, Math.max(rim, (d.x - d.grab - box.left) / box.width));
  const { view } = S.cur;
  moveTo(d.which, snap(toMs(view, f), S.cuts, (view.b - view.a) / box.width));
  seek(valueOf(d.which));
  drawTrim();
}

for (const which of ['start', 'end']) {
  const h = ends[which];
  h.addEventListener('pointerdown', (e) => {
    if (!S.cur || !canEdit() || S.busy || S.drag || e.button > 0) return;
    e.preventDefault();
    e.stopPropagation();
    h.setPointerCapture(e.pointerId);
    h.focus({ preventScroll: true });
    stopPreview();
    stopSound();
    video.pause();
    const box = trim.getBoundingClientRect();
    // The handle stays under the finger where it was grabbed, so touching it alone never moves it.
    const grab = e.clientX - (box.left + toFraction(S.cur.view, valueOf(which)) * box.width);
    S.drag = { which, id: e.pointerId, from: e.clientX, x: e.clientX, grab, moved: false, grew: false, t: 0, raf: 0 };
    S.cur.last = which;
    seek(valueOf(which));
    drawTrim();
    S.drag.raf = requestAnimationFrame(dragStep);
  });
  h.addEventListener('pointermove', (e) => {
    const d = S.drag;
    if (!d || d.id !== e.pointerId || !S.cur) return;
    d.x = e.clientX;
    if (!d.moved && Math.abs(d.x - d.from) < 3) return;
    if (!d.moved) { d.moved = true; quiet(true); }
    dragTo();
  });
  const drop = (e) => {
    if (S.drag?.id !== e.pointerId) return;
    const d = endDrag();
    if (!S.cur || !d.moved) return;
    if (d.grew || !settled(S.cur.view, fitted(), S.cur.v.startMs, S.cur.v.endMs)) refit();
    // Only now: clearing the line in the bottom bar changes its height, and nothing may move under the thumb.
    say('scene', '');
    keepDraft();
    drawTrim();
    drawDecision();
  };
  h.addEventListener('pointerup', drop);
  h.addEventListener('pointercancel', drop);
  h.addEventListener('lostpointercapture', drop);
  h.addEventListener('focus', () => { if (S.cur && S.cur.last !== which) { S.cur.last = which; drawTrim(); } });
  h.addEventListener('keydown', (e) => {
    const dir = { ArrowLeft: -1, ArrowDown: -1, ArrowRight: 1, ArrowUp: 1 }[e.key];
    if (!dir || e.altKey || e.ctrlKey || e.metaKey) return;
    e.preventDefault();
    nudge(which, dir * (e.shiftKey ? 1000 : 100));
  });
}

// Anywhere else on the strip moves the picture, never the scene. While one finger holds a handle, others do nothing.
trim.addEventListener('pointerdown', (e) => {
  if (!S.cur || S.drag || e.button > 0) return;
  e.preventDefault();
  trim.setPointerCapture(e.pointerId);
  stopPreview();
  stopSound();
  const to = (ev) => {
    const box = trim.getBoundingClientRect();
    seek(toMs(S.cur.view, Math.min(1, Math.max(0, (ev.clientX - box.left) / box.width))));
  };
  to(e);
  const move = (ev) => { if (ev.pointerId === e.pointerId && S.cur && !S.drag) to(ev); };
  trim.addEventListener('pointermove', move);
  for (const ev of ['pointerup', 'pointercancel']) trim.addEventListener(ev, () => trim.removeEventListener('pointermove', move), { once: true });
});

for (const [id, by] of [['earlier', -100], ['later', 100]]) {
  // A press moves 0.1 seconds; holding keeps going.
  let timer = null;
  let held = false;
  const stop = () => { clearTimeout(timer); timer = null; };
  $(id).addEventListener('pointerdown', () => {
    held = false;
    stop();
    const again = () => { held = true; nudge(S.cur?.last, by); timer = setTimeout(again, 110); };
    timer = setTimeout(again, 450);
  });
  for (const ev of ['pointerup', 'pointercancel', 'pointerleave', 'blur']) $(id).addEventListener(ev, stop);
  $(id).addEventListener('contextmenu', (e) => e.preventDefault());
  $(id).addEventListener('click', () => { stop(); if (!held) nudge(S.cur?.last, by); held = false; });
}
window.addEventListener('resize', () => { if (S.cur) drawTrim(); });

// ---------------- video ----------------

const track = () => S.detail?.binding?.tracks?.find((t) => t.kind === 'video') ?? null;
const toMedia = (ms) => { const c = track(); return c ? (ms - c.anchorSourceMs) / 1000 + (c.anchorPts * c.timeBase[0]) / c.timeBase[1] : ms / 1000; };
const toSource = (t) => { const c = track(); return c ? c.anchorSourceMs + t * 1000 - (c.anchorPts * c.timeBase[0] * 1000) / c.timeBase[1] : t * 1000; };
const nowMs = () => Math.max(0, toSource(video.currentTime));

function loadVideo() {
  if (S.videoItem === S.itemId) return;
  S.videoItem = S.itemId;
  S.noVideo = false;
  $('noVideo').hidden = true;
  $('player').dataset.loading = '1';
  // The start time in the address makes iPhones paint that frame before the first tap on Play.
  video.src = `${streamUrl(S.itemId)}#t=${Math.max(0, toMedia(S.cur.v.startMs)).toFixed(3)}`;
  drawPreviewButton();
}

function unloadVideo() {
  if (!S.videoItem) return;
  S.videoItem = null;
  video.removeAttribute('src');
  video.load();
}

/** Shows a moment. Seeks are sent one at a time, always the newest, so dragging stays smooth on a slow phone. */
function seek(ms) {
  S.want = Math.min(Math.max(0, ms), durationMs() ?? Infinity);
  showNow(S.want);
  pumpSeek();
}
function pumpSeek() {
  if (S.want == null || S.noVideo || video.readyState < 1 || video.seeking) return;
  const t = Math.max(0, toMedia(S.want));
  S.want = null;
  video.currentTime = Number.isFinite(video.duration) ? Math.min(t, Math.max(0, video.duration - 0.05)) : t;
}

let shownMs = 0;
function showNow(ms) {
  shownMs = ms;
  $('now').textContent = clock(ms, true);
  drawPlayhead();
}
function drawPlayhead() {
  if (!S.cur) return;
  const f = toFraction(S.cur.view, shownMs);
  $('playhead').hidden = f < 0 || f > 1;
  $('playhead').style.left = `${f * 100}%`;
}

let following = 0;
function follow(run) {
  if (run !== following || video.paused || !S.cur) return;
  const now = nowMs();
  if (S.preview && !video.seeking) {
    const step = previewStep(S.preview, now);
    video.muted = step === 'silent';
    if (step === 'stop') { stopPreview(); seek(S.cur.v.startMs); return; }
    if (step === 'jump') video.currentTime = toMedia(S.preview.endMs) + 0.02;
  }
  showNow(nowMs());
  requestAnimationFrame(() => follow(run));
}

video.addEventListener('loadedmetadata', pumpSeek);
video.addEventListener('seeked', () => { if (S.want == null && !S.drag && video.paused && S.cur) showNow(shownMs); pumpSeek(); });
video.addEventListener('loadeddata', () => {
  $('player').dataset.loading = '0';
  // Some browsers play the sound of a file whose picture they cannot decode.
  if (S.videoItem && video.videoWidth === 0) cannotPlay();
});
video.addEventListener('waiting', () => { $('player').dataset.loading = '1'; });
for (const ev of ['playing', 'canplay', 'pause']) video.addEventListener(ev, () => { $('player').dataset.loading = '0'; });
video.addEventListener('play', () => { $('playBtn').dataset.playing = '1'; $('playBtn').setAttribute('aria-label', 'Pause'); follow(++following); });
video.addEventListener('pause', () => {
  $('playBtn').dataset.playing = '0';
  $('playBtn').setAttribute('aria-label', 'Play');
  if (S.preview && !video.ended && !video.seeking) stopPreview();
});
video.addEventListener('ended', () => stopPreview());
video.addEventListener('error', async () => {
  const itemId = S.videoItem;
  if (!itemId || !video.getAttribute('src')) return;
  // A file the browser cannot decode and a server that did not answer look the same to the player, so ask.
  const res = await fetch(streamUrl(itemId), { headers: { Range: 'bytes=0-0' } }).catch(() => null);
  if (S.videoItem === itemId) cannotPlay(res?.ok ? null : 'load');
});

function cannotPlay(why = null) {
  stopPreview();
  S.noVideo = true;
  $('player').dataset.loading = '0';
  $('noVideoText').textContent = why === 'load'
    ? 'The movie did not load. Check the connection to Jellyfin, then try again.'
    : 'This browser cannot play this movie file. You can still set the start and end here, and use Play the sound to check them.';
  $('noVideoBtn').hidden = why !== 'load';
  $('noVideoBtn').textContent = 'Try again';
  $('noVideo').hidden = false;
  drawPreviewButton();
}
$('noVideoBtn').addEventListener('click', () => { S.videoItem = null; loadVideo(); if (S.cur) seek(S.cur.v.startMs); });

$('playBtn').addEventListener('click', () => {
  if (S.preview) { stopPreview(); return; }
  stopSound();
  video.muted = false;
  if (video.paused) video.play().catch(() => {}); else video.pause();
});

function drawPreviewButton() {
  $('previewText').textContent = S.noVideo ? (S.sound ? 'Stop the sound' : 'Play the sound')
    : S.preview ? 'Stop preview' : ({ mute: 'Preview mute', mark: 'Preview' }[S.cur?.v.action] ?? 'Preview skip');
}

function startPreview() {
  S.preview = previewPlan(S.cur.v, durationMs());
  S.want = null;
  video.currentTime = Math.max(0, toMedia(S.preview.fromMs));
  drawPreviewButton();
  video.play().catch(() => { stopPreview(); say('scene', 'The preview did not start. Tap Preview again.', 'bad'); });
}
function stopPreview() {
  if (!S.preview) return;
  S.preview = null;
  video.muted = false;
  video.pause();
  drawPreviewButton();
}

/** For a file this browser cannot play: up to 15 seconds of its sound around the scene, made by Jellyfin on the spot. */
async function playSound() {
  const win = auditionWindow(S.cur.v.startMs, S.cur.v.endMs, durationMs());
  if (!win) return;
  const sound = { abort: new AbortController(), audio: null, url: null };
  S.sound = sound;
  drawPreviewButton();
  say('scene', 'Getting the sound…');
  let res;
  try { res = await markingBlob(`items/${S.itemId}/audio-preview?startMs=${win[0]}&endMs=${win[1]}`, { signal: sound.abort.signal }); } catch { res = { status: 0 }; }
  if (S.sound !== sound) return;
  if (!res.blob) { stopSound(); say('scene', 'Jellyfin could not make a sound preview of this scene. Try again in a moment.', 'bad'); return; }
  sound.url = URL.createObjectURL(res.blob);
  sound.audio = new Audio(sound.url);
  const { startMs, endMs, action } = S.cur.v;
  const tick = () => {
    if (S.sound !== sound) return;
    const now = win[0] + sound.audio.currentTime * 1000;
    sound.audio.muted = action === 'mute' && now >= startMs && now < endMs;
    showNow(now);
    requestAnimationFrame(tick);
  };
  sound.audio.addEventListener('ended', () => { if (S.sound === sound) { stopSound(); say('scene', ''); } });
  say('scene', endMs + 1000 > win[1] ? 'Playing the first 15 seconds.' : 'Playing the sound from 2 seconds before the start.');
  sound.audio.play().then(tick, () => { if (S.sound === sound) { stopSound(); say('scene', 'The sound did not start. Tap Play the sound again.', 'bad'); } });
}
function stopSound() {
  const s = S.sound;
  if (!s) return;
  S.sound = null;
  s.abort.abort();
  s.audio?.pause();
  if (s.url) URL.revokeObjectURL(s.url);
  drawPreviewButton();
}

$('previewBtn').addEventListener('click', () => {
  if (!S.cur) return;
  if (S.preview) return stopPreview();
  if (S.sound) { stopSound(); say('scene', ''); return; }
  if (S.noVideo) void playSound(); else startPreview();
});

// ---------------- camera cuts, looked up quietly in the background ----------------

function stopCuts() {
  S.cutsAbort?.abort();
  S.cutsAbort = null;
  if (S.cutsState === 'loading') S.cutsState = 'none';
}

function addCuts(scene, shots) {
  const all = mergeCuts(S.cutsCache.get(scene.id) ?? [], cutsFrom(shots));
  S.cutsCache.set(scene.id, all);
  if (S.cur?.id === scene.id) { S.cuts = all; S.cutsState = 'ready'; if (!S.drag) drawTrim(); }
}

/**
 * The server reads a stretch of the movie to find cuts, one search at a time, and that can take minutes. Trimming works
 * meanwhile. A busy server is asked again later without bothering anyone, and any failure only means no ticks.
 */
async function loadCuts(scene) {
  stopCuts();
  const known = S.cutsCache.get(scene.id);
  if (known) { S.cuts = known; S.cutsState = 'ready'; drawTrim(); return; }
  const ctrl = new AbortController();
  S.cutsAbort = ctrl;
  S.cutsState = 'loading';
  drawTrim();
  const itemId = S.itemId;
  try {
    // Someone stepping quickly through the list should not start a search for every scene they pass.
    await sleep(500);
    for (let tries = 0; tries < 60 && !ctrl.signal.aborted; tries++) {
      const res = await api(`items/${itemId}/find-edges`, { method: 'POST', body: { atMs: anchorMs(scene) }, signal: ctrl.signal });
      if (ctrl.signal.aborted) return;
      if (res.status === 200) { addCuts(scene, res.body?.shots); return; }
      if (res.refusal !== 'SearchAlreadyRunning') break;
      await sleep(5000);
    }
  } catch { /* stopped, or the connection dropped */ }
  if (S.cutsAbort === ctrl) { S.cutsAbort = null; S.cutsState = 'none'; if (S.cur) drawTrim(); }
}

// ---------------- find the scene ----------------

const findSay = (text, tone = '') => { $('findStatus').textContent = text; $('findStatus').dataset.tone = tone; };
const onScreen = () => (S.cur ? `${S.itemId}|${S.cur.id}|${S.cur.scene.mark?.rev}|${S.cur.v.startMs}|${S.cur.v.endMs}|${S.cur.v.category}` : null);

function closeConsent() {
  S.consent = null;
  $('consent').hidden = true;
}

function drawFind() {
  $('findText').textContent = S.find ? 'Stop searching' : 'Find the scene';
  $('findBtn').setAttribute('aria-busy', String(Boolean(S.find)));
}

function stopFind() {
  const was = S.find;
  S.find = null;
  was?.ctrl.abort();
  closeConsent();
  drawFind();
  return was;
}

const answered = (res) => res.status !== 409 || res.refusal !== 'SearchAlreadyRunning';

async function find(confirmHost = null) {
  if (!S.cur || !canEdit() || S.find) return;
  // The quiet search for cuts gives way: the server runs one at a time, and this one returns the cuts as well.
  stopCuts();
  stopPreview();
  stopSound();
  closeConsent();
  const { scene, v } = S.cur;
  const run = { ctrl: new AbortController(), sentTo: confirmHost };
  S.find = run;
  drawFind();
  drawTrim();
  const itemId = S.itemId;
  const { category } = v;
  // The search is for the scene as it is at the tap. Anything the person changes from here on makes its answer moot.
  const before = onScreen();
  const moved = () => S.drag || before !== onScreen();
  const TOO_LATE = 'You changed this scene before the search began, so nothing was searched. Tap Find the scene again.';
  const mine = () => S.find === run;
  const end = (text, tone) => {
    S.find = null;
    drawFind();
    if (text != null) findSay(text, tone);
    if (S.cur && S.cutsState !== 'ready' && !S.consent) void loadCuts(S.cur.scene);
  };
  const ask = (plan) => {
    const text = edgeFinderConfirmMessage(plan);
    if (!text) return end('Could not tell where the stills would go, so nothing was sent.', 'bad');
    S.consent = { host: plan.host };
    end('');
    $('consentText').textContent = text;
    $('consent').hidden = false;
    $('consent').scrollIntoView({ block: 'nearest' });
    $('consentSend').focus({ preventScroll: true });
  };
  try {
    let model = Boolean(confirmHost);
    if (!confirmHost && isEdgePictureCategory(category)) {
      findSay('Getting ready to search…');
      const res = await api(`items/${itemId}/find-edges/plan`, { signal: run.ctrl.signal });
      if (!mine()) return;
      if (moved()) return end(TOO_LATE, 'bad');
      if (res.status !== 200) return end(res.status ? formatEdgeFinderRefusal(res.refusal, res.status) : problem(res, 'start the search'), 'bad');
      const plan = res.body;
      model = Boolean(plan?.configured);
      if (model && plan.isOutside) {
        if (plan.outsideRule === 'never') return end(`${formatEdgeFinderRefusal('OutsideModelNotAllowed', 403)} Nothing was sent.`, 'bad');
        if (plan.insecureOutsideKey) return end(formatEdgeFinderRefusal('InsecureOutsideKey', 422), 'bad');
        if (plan.outsideRule === 'ask') return ask(plan);
        run.sentTo = plan.host;
      }
    }
    findSay(model ? 'Looking at the pictures around your press. This can take a few minutes.' : 'Looking for camera cuts. This can take a minute.');
    const body = { atMs: anchorMs(scene), ...(category ? { category } : {}), ...(confirmHost ? { confirmOutsideHost: confirmHost } : {}) };
    let res;
    // The search this one replaced may need a moment to let go of the server.
    for (let tries = 0; tries < 10; tries++) {
      res = await api(`items/${itemId}/find-edges`, { method: 'POST', body, signal: run.ctrl.signal });
      if (!mine() || answered(res)) break;
      await sleep(700);
      if (!mine()) return;
      if (moved()) return end(TOO_LATE, 'bad');
    }
    if (!mine()) return;
    if (res.status === 409 && res.refusal === 'OutsideConfirmationRequired') {
      const again = await api(`items/${itemId}/find-edges/plan`, { signal: run.ctrl.signal });
      if (!mine()) return;
      if (moved()) return end(TOO_LATE, 'bad');
      return ask(again.body);
    }
    if (res.status !== 200) {
      const sent = res.body?.sentStills > 0 && res.body.host ? ` ${res.body.sentStills === 1 ? '1 still' : `${res.body.sentStills} stills`} may already have gone to ${res.body.host}.` : '';
      return end((res.status ? formatEdgeFinderRefusal(res.refusal, res.status) : problem(res, 'finish the search')) + sent, 'bad');
    }
    addCuts(scene, res.body?.shots);
    if (moved()) return end('You changed this scene during the search, so its start and end were left alone. Search again if you still want a suggestion.', 'bad');
    const r = res.body;
    if (r?.found && r.startMs != null && r.endMs > r.startMs) {
      Object.assign(S.cur.v, moveEnd('end', r.endMs, { startMs: Math.max(0, Math.round(r.startMs)), endMs: r.endMs }, durationMs()));
      S.cur.last = 'start';
      refit();
      seek(S.cur.v.startMs);
      keepDraft();
      drawDecision();
    }
    end(finderNote(r, category));
    drawTrim();
  } catch {
    if (mine()) end('The search was interrupted. Try again.', 'bad');
  }
}

$('findBtn').addEventListener('click', () => {
  if (!S.find) return void find();
  const was = stopFind();
  findSay(was.sentTo ? `Search stopped. Some stills may already have gone to ${was.sentTo}.` : 'Search stopped. Nothing was changed.');
  if (S.cur) void loadCuts(S.cur.scene);
});
$('consentSend').addEventListener('click', () => { const c = S.consent; if (c) void find(c.host); $('findBtn').focus({ preventScroll: true }); });
$('consentCancel').addEventListener('click', () => {
  closeConsent();
  findSay('Search canceled. Nothing was sent.');
  if (S.cur && S.cutsState !== 'ready') void loadCuts(S.cur.scene);
  $('findBtn').focus({ preventScroll: true });
});

// ---------------- opened from the TV ----------------

/**
 * Finds the scene a link or the TV means. A link that names a press means that press and nothing near it; one with only a
 * time means the nearest scene within half a minute.
 */
function sceneFor(capture, atMs) {
  if (capture) return S.scenes.find((s) => s.press?.ref === capture || s.mark?.provenance?.from?.includes(capture)) ?? null;
  if (!Number.isFinite(atMs)) return null;
  const near = (s) => Math.min(Math.abs((s.pressMs ?? s.atMs) - atMs), Math.abs(s.atMs - atMs));
  const [best] = [...S.scenes].sort((a, b) => near(a) - near(b));
  return best && near(best) <= 30_000 ? best : null;
}

async function openFromLink(item, capture, atMs, { fromHere = false } = {}) {
  const sameMovie = S.itemId === item;
  const from = S.view;
  if (S.itemId !== item) {
    leaveScene();
    closeItem();
    S.itemId = item;
    if (!(await loadItem())) return;
  } else if (!(await loadItem())) return;
  const scene = sceneFor(capture, atMs);
  // From inside the page the movie's own list goes behind the scene, whichever movie was open before.
  if (fromHere && scene && !(sameMovie && ['list', 'scene'].includes(from))) {
    history.pushState({ depth: (history.state?.depth ?? 0) + 1 }, '', address(item, null));
    S.view = 'list';
  } else S.view = from;
  // The message below belongs to the list, so a computer does not open some other scene next to it.
  S.stayOnList = !scene;
  await go(item, scene?.id ?? null, fromHere && !(sameMovie && from === 'scene') ? 'push' : 'replace');
  if (S.itemId !== item || S.view !== 'list') return;
  if (!scene && (capture || Number.isFinite(atMs))) {
    say('list', capture
      ? `Your press${Number.isFinite(atMs) ? ` at ${clock(atMs)}` : ''} has not reached Jellyfin yet. Open this page again in a moment.`
      : `There is no saved scene near ${clock(atMs)}. Press the button during the movie, or add one in Tools.`);
  }
}

async function checkHandoff() {
  if (!session() || !S.me?.mayMark) return;
  const gen = S.handoffGen;
  const res = await api('handoff');
  // The banner pushes the page down, so it waits until the finger is off the handle; the next look shows it.
  if (gen !== S.handoffGen || S.drag) return;
  const h = res.status === 200 && res.body?.active ? res.body : null;
  // Nothing to offer when that scene is already open.
  const open = h && S.cur && h.captureRef && S.cur.scene.press?.ref === h.captureRef;
  S.handoff = open ? null : h;
  $('handoffBanner').hidden = !S.handoff;
  if (S.handoff) $('handoffText').textContent = `Open the scene you just marked in ${h.itemName ?? 'this movie'} at ${clock(h.atMs)}?`;
}

async function closeHandoff() {
  S.handoffGen++;
  S.handoff = null;
  $('handoffBanner').hidden = true;
  await api('handoff', { method: 'DELETE' });
}

$('handoffOpen').addEventListener('click', async () => {
  const h = S.handoff;
  if (!h) return;
  await closeHandoff();
  // Trims on the open scene are kept in this tab, so switching loses nothing.
  await openFromLink(h.itemId, h.captureRef ?? null, Number(h.atMs), { fromHere: true });
});
$('handoffDismiss').addEventListener('click', () => void closeHandoff());

// ---------------- wiring ----------------

$('listBack').addEventListener('click', toMovies);
$('sceneBack').addEventListener('click', toList);
$('turnOn').addEventListener('click', () => void turnOn());
$('approveBtn').addEventListener('click', () => void approve());
$('dropBtn').addEventListener('click', () => void drop());
for (const id of ['listUndo', 'sceneUndo']) $(id).addEventListener('click', () => void undoDrop(S.undo));
$('signOutBtn').addEventListener('click', async () => {
  dropDrafts();
  await signOut();
  location.reload();
});
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState !== 'visible') { video.pause(); clearTimeout(S.poll); return; }
  void checkHandoff();
  // Presses made during the movie should be here when the parent looks at the phone again.
  if (S.view === 'movies') void loadMovies(S.gen);
  else if (S.view === 'list' || (S.view === 'scene' && fileNote(S.detail)?.busy)) void refresh();
});
window.addEventListener('online', () => { if (fileNote(S.detail)?.busy) void refresh(); });

let watching = null;
loginForm('Browser', async () => {
  const me = await api('me');
  if (me.status === 401) return;
  if (me.status !== 200) {
    message(me.refusal === 'NotAPerson' ? 'Sign in as a person' : 'This page could not start', problem(me, 'load this page'), () => location.reload());
    return;
  }
  S.me = me.body;
  dropDrafts(S.me.user);
  $('loginStatus').textContent = '';
  $('who').textContent = session()?.name ?? '';
  if (!S.me.mayMark) {
    message('This account cannot check scenes', 'It can mark moments during a movie, and a household reviewer checks them. By default every Jellyfin administrator is a reviewer. To check scenes here, sign out and sign in with such an account.');
    return;
  }
  watching ??= window.setInterval(() => { if (document.visibilityState === 'visible') void checkHandoff(); }, 15_000);
  const link = here();
  if (link.item && (link.capture || Number.isFinite(link.at))) await openFromLink(link.item, link.capture, link.at);
  else {
    await open();
    // With one movie to check there is nothing to pick.
    const todo = S.movies.filter((m) => m.toCheck > 0);
    if (S.view === 'movies' && todo.length === 1) await go(todo[0].itemId, null, 'push');
  }
  void checkHandoff();
});
