// Shared by the capture and review pages. Both are served by the Cleanyfin plugin on Jellyfin's own
// origin, so every call is same-origin: no CORS setting, no second server. Sign-in is Jellyfin's own
// AuthenticateByName; the token stays in this browser and is sent only to this server.

export const BASE = location.pathname.replace(/\/Cleanyfin\/marking\/[^/]*$/, '');
const AUTH_KEY = 'cleanyfin-marking-auth';
const DEVICE_KEY = 'cleanyfin-marking-device';

export const $ = (id) => {
  const el = document.getElementById(id);
  if (!el) throw new Error(`missing #${id}`);
  return el;
};

function deviceId() {
  let id = localStorage.getItem(DEVICE_KEY);
  if (!id) {
    id = Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
    localStorage.setItem(DEVICE_KEY, id);
  }
  return id;
}

export function session() {
  try { return JSON.parse(localStorage.getItem(AUTH_KEY) ?? 'null'); } catch { return null; }
}

function header(device, token) {
  const q = (s) => String(s).replace(/["\\]/g, '');
  return `MediaBrowser Client="Cleanyfin marking", Device="${q(device)}", DeviceId="${deviceId()}", Version="0.2.0"` +
    (token ? `, Token="${q(token)}"` : '');
}

export async function signIn(device, username, password) {
  const res = await fetch(`${BASE}/Users/AuthenticateByName`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: header(device) },
    body: JSON.stringify({ Username: username, Pw: password }),
  });
  if (!res.ok) throw new Error(res.status === 401 ? 'Wrong name or password.' : `Sign-in failed (${res.status}).`);
  const body = await res.json();
  const s = { token: body.AccessToken, userId: body.User.Id.replace(/-/g, ''), name: body.User.Name, device };
  localStorage.setItem(AUTH_KEY, JSON.stringify(s));
  return s;
}

export async function signOut() {
  const s = session();
  localStorage.removeItem(AUTH_KEY);
  if (s) await fetch(`${BASE}/Sessions/Logout`, { method: 'POST', headers: { Authorization: header(s.device, s.token) } }).catch(() => {});
}

/** A Jellyfin call as the signed-in person. Returns { status, body } and never throws on an HTTP refusal. */
export async function jf(path, { method = 'GET', body, headers: extraHeaders, signal } = {}) {
  const s = session();
  const headers = { Authorization: header(s?.device ?? 'Browser', s?.token), ...(extraHeaders ?? {}) };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(`${BASE}${path}`, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), signal });
  const text = await res.text();
  let parsed = null;
  try { parsed = text ? JSON.parse(text) : null; } catch { parsed = null; }
  if (res.status === 401) localStorage.removeItem(AUTH_KEY);
  return { status: res.status, body: parsed, text, refusal: res.headers.get('X-Cleanyfin-Refusal') ?? parsed?.refusal ?? null };
}

export const marking = (path, options) => jf(`/Cleanyfin/marking/${path}`, options);

/** Binary fetch against the marking API (e.g. bounded WAV audio preview) using the same person auth header. */
export async function markingBlob(path, { signal } = {}) {
  const s = session();
  const headers = { Authorization: header(s?.device ?? 'Browser', s?.token) };
  const res = await fetch(`${BASE}/Cleanyfin/marking/${path}`, { method: 'GET', headers, signal });
  if (res.status === 401) localStorage.removeItem(AUTH_KEY);
  if (!res.ok) {
    let parsed = null;
    try { parsed = await res.json(); } catch { parsed = null; }
    return { status: res.status, blob: null, refusal: res.headers.get('X-Cleanyfin-Refusal') ?? parsed?.refusal ?? null };
  }
  return { status: res.status, blob: await res.blob(), refusal: null };
}

/** A small picture of one moment, in the video's own seconds: the frame on screen then, not the one after it. */
export async function stillOf(itemId, t, frameRate, signal) {
  const atMs = Math.max(0, Math.ceil(t * 1000 - (frameRate > 0 ? 1000 / frameRate - 1 : 0)));
  return (await markingBlob(`items/${itemId}/still?atMs=${atMs}`, { signal })).blob;
}

/** The original, through Jellyfin's ordinary static stream. A video element cannot send headers, so the token rides in ApiKey. */
export function streamUrl(itemId) {
  const s = session();
  return `${BASE}/Videos/${itemId}/stream?static=true&mediaSourceId=${itemId}&ApiKey=${encodeURIComponent(s?.token ?? '')}`;
}

/** Safari, and every browser on an iPhone or iPad. They stay black on a Matroska file without reporting an error. */
const APPLE = navigator.vendor === 'Apple Computer, Inc.';
const HLS = 'application/vnd.apple.mpegurl';
const STALLED_MS = 25_000;
// A converted stream that breaks after it has played is asked for again, but not without end.
const RETRIES = 6;
const RETRIES_WITHIN_MS = 60_000;
// How long the picture may trail the wanted moment before it is covered, and how long a finger rests before a jump that
// is still loading is given up for the newest one. A converted stream takes seconds to start again after every jump, so
// there the video waits for a longer rest and stills show the way.
const TRAIL_MS = 250;
const REST_MS = 150;
const REST_CONVERTED_MS = 400;
const SLOW_MS = 5000;

/**
 * What Jellyfin should convert to. Always re-encoded: that puts a keyframe every second, so dragging stays quick and
 * every picture keeps its exact time in the movie, whatever file it came from. In MP4 pieces, not MPEG-TS: with those a
 * WebKit player showed pictures up to 5 seconds away from its own clock, and a mark would have been that far off.
 */
const CONVERT = {
  MaxStreamingBitrate: 8_000_000,
  DirectPlayProfiles: [{ Type: 'Video', Container: 'mp4,m4v,mov', VideoCodec: 'h264,hevc', AudioCodec: 'aac,mp3,ac3,eac3,alac' }],
  TranscodingProfiles: [{
    Type: 'Video', Protocol: 'hls', Container: 'mp4', VideoCodec: 'h264', AudioCodec: 'aac', Context: 'Streaming',
    MaxAudioChannels: '2', MinSegments: 1, SegmentLength: 1, BreakOnNonKeyFrames: false,
  }],
  CodecProfiles: [{ Type: 'Video', Codec: 'h264', Conditions: [{ Condition: 'LessThanEqual', Property: 'Width', Value: '1280', IsRequired: true }] }],
  SubtitleProfiles: [],
};

/** Asks Jellyfin how this browser should get the movie. Null when Jellyfin offers nothing it can play. */
async function askJellyfin(itemId, mustConvert) {
  const res = await jf(`/Items/${itemId}/PlaybackInfo?userId=${session()?.userId ?? ''}`, {
    method: 'POST',
    body: {
      DeviceProfile: CONVERT, MediaSourceId: itemId, SubtitleStreamIndex: -1, AutoOpenLiveStream: false,
      EnableDirectPlay: !mustConvert, EnableDirectStream: false, EnableTranscoding: true, AllowVideoStreamCopy: false,
    },
  });
  if (res.status !== 200) throw new Error(`playback info ${res.status}`);
  const source = res.body?.MediaSources?.[0];
  if (!mustConvert && source?.SupportsDirectPlay) return { url: streamUrl(itemId), converted: false };
  return source?.TranscodingUrl ? { url: `${BASE}${source.TranscodingUrl}`, converted: true } : null;
}

/**
 * Plays a movie in a video element: the original where the browser can, otherwise Jellyfin's own converted stream, which
 * Jellyfin makes while it is watched. Create it before adding 'error' listeners: they then only hear about a movie that
 * cannot be played either way, and `failure` says whether it was the file ('format') or the connection ('load').
 */
export function moviePlayer(video) {
  let run = 0;
  let now = null; // { itemId, startS, converted, url, played, retries }
  let stall = null;
  const player = { failure: null, load, unload, get converted() { return Boolean(now?.converted); } };

  function stopConverting() {
    if (!now?.converted || !now.url) return;
    const q = new URL(now.url, location.href).searchParams;
    const s = session();
    now.url = null;
    void fetch(`${BASE}/Videos/ActiveEncodings?deviceId=${encodeURIComponent(q.get('DeviceId') ?? '')}&playSessionId=${encodeURIComponent(q.get('PlaySessionId') ?? '')}`,
      { method: 'DELETE', keepalive: true, headers: { Authorization: header(s?.device ?? 'Browser', s?.token) } }).catch(() => {});
  }

  function show(url, converted) {
    const wanted = !video.paused;
    Object.assign(now, { url, converted });
    // The start time in the address makes iPhones paint that frame before the first tap on Play.
    video.src = `${url}#t=${now.startS.toFixed(3)}`;
    if (wanted) video.play().catch(() => {});
  }

  function fail(why) {
    player.failure = why;
    video.dispatchEvent(new Event('error'));
  }

  async function ask(mustConvert) {
    const mine = run;
    const got = await askJellyfin(now.itemId, mustConvert).catch(() => undefined);
    if (mine !== run) return;
    if (got) show(got.url, got.converted);
    else fail(got === null ? 'format' : 'load');
  }

  function load(itemId, startS = 0) {
    unload();
    now = { itemId, startS: Math.max(0, startS), converted: false, url: null, played: false, retries: [] };
    if (APPLE && video.canPlayType(HLS)) void ask(false);
    else show(streamUrl(itemId), false);
  }

  function unload() {
    run++;
    clearTimeout(stall);
    stopConverting();
    player.failure = null;
    now = null;
    if (video.getAttribute('src')) { video.removeAttribute('src'); video.load(); }
  }

  /** The original did not play. True when the converted stream is being tried instead. */
  function convertInstead() {
    if (!now || now.converted || player.failure || !video.canPlayType(HLS)) return false;
    if (video.readyState >= 1 && Number.isFinite(video.currentTime)) now.startS = Math.max(0, video.currentTime);
    now.converted = true;
    void ask(true);
    return true;
  }

  /**
   * Chrome now and then reports a broken stream after a jump into a part Jellyfin has just converted. The movie itself is
   * fine, so ask for a new stream and go on from the same moment. True when that is being tried.
   */
  function askAgain() {
    if (!now?.converted || !now.played || player.failure) return false;
    const at = performance.now();
    now.retries = now.retries.filter((t) => at - t < RETRIES_WITHIN_MS);
    if (now.retries.length >= RETRIES) return false;
    now.retries.push(at);
    now.played = false;
    if (Number.isFinite(video.currentTime)) now.startS = Math.max(0, video.currentTime);
    stopConverting();
    void ask(true);
    return true;
  }

  video.addEventListener('error', (e) => {
    clearTimeout(stall);
    if (!now || convertInstead() || askAgain()) { e.stopImmediatePropagation(); return; }
    player.failure ??= 'format';
  });
  // Some browsers play the sound of a file whose picture they cannot decode.
  video.addEventListener('loadeddata', (e) => {
    if (!now) return;
    if (video.videoWidth > 0) { now.played = true; return; }
    e.stopImmediatePropagation();
    if (!convertInstead()) fail('format');
  });
  // Pressing Play and getting neither a picture nor an error must not leave a black screen.
  const watch = () => {
    clearTimeout(stall);
    stall = setTimeout(() => {
      if (!now || video.paused || video.readyState >= 3 || player.failure) return;
      if (!convertInstead()) fail('load');
    }, STALLED_MS);
  };
  for (const ev of ['play', 'waiting']) video.addEventListener(ev, watch);
  for (const ev of ['playing', 'pause']) video.addEventListener(ev, () => clearTimeout(stall));
  window.addEventListener('pagehide', stopConverting);
  return player;
}

/**
 * Knows which moment the picture on screen belongs to. A video element keeps showing the old picture until a new one has
 * loaded, which looks as if the old picture were the wanted moment. `player` (the element around the video) gets
 * data-behind="1" while the picture is not the wanted one, and "slow" when that takes long; the page covers it then.
 * Jumps go out one at a time, always the newest, so dragging stays smooth. Once the wanted moment stays the same for a
 * moment, a jump still loading is given up for it. Jumps made by setting currentTime directly are followed too.
 *
 * `getStill(t, signal)` answers a small picture of a moment as a Blob, or null. It is drawn on the canvas in the cover
 * under the same rule as the video (data-still="1"), and `converted()` says whether the video itself is slow to jump.
 * Then a still comes first and the video follows once it is there, so the two do not slow each other down. (Stopping
 * Jellyfin's conversion during a drag would make stills quicker yet, but the video then often fails to come back.)
 */
export function pictureKeeper(video, player, { getStill = null, converted = () => false } = {}) {
  const canvas = player.querySelector?.('.catching canvas');
  const FRAMES = typeof video.requestVideoFrameCallback === 'function';
  const patient = () => Boolean(getStill && canvas && converted());
  let wanted = null;   // { t, at, next }: the newest wanted moment, when it was asked for, and what replaced it
  let sent = null;     // the wanted moment the video element was last told to show
  let since = null;    // when the picture on screen stopped being the wanted one; null while it is right
  let landing = null;  // the jump whose picture is awaited
  let frameAt = null;  // the start of the frame last painted, where the browser reports it
  let coverTimer = null;
  let restTimer = null;
  let askTimer = null;
  let still = null;    // the wanted moment the still on the canvas belongs to
  let asking = null;   // { of, abort }: the still being made
  let failed = null;   // the wanted moment no still could be made for
  let stillTimer = null;
  let rested = false;  // the finger has stopped, so a slow video may follow

  function draw() {
    clearTimeout(coverTimer);
    const late = since == null ? 0 : performance.now() - since;
    const behind = since != null && (late >= TRAIL_MS || still === wanted);
    player.dataset.behind = !behind ? '0' : late < SLOW_MS ? '1' : 'slow';
    if (since != null && late < SLOW_MS) coverTimer = setTimeout(draw, (late < TRAIL_MS ? TRAIL_MS : SLOW_MS) - late + 1);
    clearTimeout(stillTimer);
    const old = !still ? Infinity : still.next ? performance.now() - still.next.at : 0;
    player.dataset.still = old < TRAIL_MS ? '1' : '0';
    if (still?.next && old < TRAIL_MS) stillTimer = setTimeout(draw, TRAIL_MS - old + 1);
    // A still of a moment left behind longer ago than this could never be shown, so it makes room for the newest one.
    if (asking?.of.next) {
      const left = performance.now() - asking.of.next.at;
      clearTimeout(askTimer);
      if (left >= TRAIL_MS) { asking.abort.abort(); asking = null; } else askTimer = setTimeout(draw, TRAIL_MS - left + 1);
    }
    if (since != null && (behind || converted())) void askStill();
    if (rested && patient() && (still === wanted || failed === wanted)) send();
  }

  /** One still at a time, always of the newest moment. */
  async function askStill() {
    if (!getStill || !canvas || asking || !wanted || still === wanted || failed === wanted) return;
    const mine = { of: wanted, abort: new AbortController() };
    asking = mine;
    let bitmap = null;
    try {
      const blob = await getStill(mine.of.t, mine.abort.signal);
      if (blob) bitmap = await createImageBitmap(blob);
    } catch { /* the cover says it is loading */ }
    if (asking !== mine) { bitmap?.close(); return; }
    asking = null;
    if (bitmap) {
      canvas.width = bitmap.width;
      canvas.height = bitmap.height;
      canvas.getContext('2d').drawImage(bitmap, 0, 0);
      bitmap.close();
      still = mine.of;
    } else {
      failed = mine.of;
    }
    draw();
  }
  function dropStill() {
    asking?.abort.abort();
    asking = null;
    still = null;
    failed = null;
  }

  function want(t) {
    // A finger that holds still, or a handle held by a camera cut, asks for the same moment over and over.
    if (since != null && wanted && Math.abs(wanted.t - t) < 0.001) return;
    const next = { t, at: performance.now(), next: null };
    if (wanted) wanted.next = next;
    wanted = next;
    // The moment already on screen needs no loading.
    if (since == null) {
      if (video.readyState >= 2 && !video.seeking && Math.abs(video.currentTime - t) < 0.001) sent = next;
      else since = next.at;
    }
    draw();
  }

  function send() {
    if (!wanted || sent === wanted || video.readyState < 1) return;
    sent = wanted;
    const end = Number.isFinite(video.duration) ? Math.max(0, video.duration - 0.05) : Infinity;
    video.currentTime = Math.min(wanted.t, end);
  }

  /** The picture of the jump last sent is on screen. */
  function arrived() {
    landing = null;
    if (sent === wanted) { since = null; dropStill(); } else if (sent) since = sent.next.at;
    draw();
    // On a converted stream the video goes only where the finger rests; the rest timer sends it there.
    if (!patient()) send();
  }

  /** 'seeked' can come before the new picture is painted, so wait for the painted one where the browser reports it. */
  function awaitPicture() {
    const mine = { painted: false, seeked: false };
    landing = mine;
    if (!FRAMES) return;
    const painted = (_, frame) => {
      frameAt = frame.mediaTime;
      if (landing !== mine) return;
      if (mine.seeked) arrived();
      else if (Math.abs(frame.mediaTime - video.currentTime) < 0.1) mine.painted = true;
      else video.requestVideoFrameCallback(painted);
    };
    video.requestVideoFrameCallback(painted);
  }

  video.addEventListener('seeking', () => {
    // A jump the page made itself, such as the one inside a skip preview.
    if (!sent || (Math.abs(video.currentTime - sent.t) > 0.1 && !(video.currentTime < sent.t && sent.t > video.duration - 0.1))) {
      want(video.currentTime);
      sent = wanted;
    }
    awaitPicture();
  });
  video.addEventListener('seeked', () => {
    const mine = landing;
    if (!mine) { if (!video.seeking) arrived(); return; }
    mine.seeked = true;
    // Nothing new is painted when the jump stays within the frame on screen.
    const into = video.currentTime - (frameAt ?? Infinity);
    if (mine.painted || !FRAMES || (video.paused && into >= 0 && into < 0.03)) { arrived(); return; }
    // Nor in longer frames than that, or while the page is in the background.
    setTimeout(() => { if (landing === mine && !video.seeking) arrived(); }, 200);
  });
  video.addEventListener('loadedmetadata', () => send());
  video.addEventListener('loadeddata', () => { if (!video.seeking && !landing && (!wanted || sent === wanted)) arrived(); });
  video.addEventListener('playing', () => { if (!video.seeking && !landing && since != null && sent === wanted) arrived(); });
  // Play starts at the wanted moment, also when the video had not been sent there yet.
  video.addEventListener('play', () => { frameAt = null; send(); });
  video.addEventListener('pause', () => { frameAt = null; });
  // Another stream takes over, so a jump sent to the last one is sent again. Without one the player itself goes on from
  // where it was, which after playing for a while is not the moment last wanted.
  video.addEventListener('emptied', () => {
    sent = null;
    landing = null;
    frameAt = null;
    if (since == null) wanted = null;
    draw();
  });

  return {
    /** Shows a moment, in the video's own seconds, as soon as the one still loading allows it. */
    show(t) {
      const before = wanted;
      want(t);
      if (wanted === before) return;
      clearTimeout(restTimer);
      rested = false;
      if (patient()) restTimer = setTimeout(() => { rested = true; draw(); }, REST_CONVERTED_MS);
      else if (!video.seeking && !landing) send();
      else restTimer = setTimeout(send, REST_MS);
    },
    /** Goes to a moment at once, even when another one is still loading. */
    jump(t) {
      want(t);
      clearTimeout(restTimer);
      send();
    },
    /** Nothing is wanted any more: the movie was closed or cannot be played. */
    clear() {
      clearTimeout(restTimer);
      dropStill();
      wanted = null; sent = null; since = null; landing = null;
      draw();
    },
  };
}

export const fmt = (ms, exact = false) => {
  const neg = ms < 0;
  ms = Math.abs(ms);
  const s = Math.floor(ms / 1000);
  const hh = Math.floor(s / 3600);
  const mm = String(Math.floor((s % 3600) / 60)).padStart(2, '0');
  const ss = String(s % 60).padStart(2, '0');
  const frac = exact ? `.${String(Math.floor(ms % 1000)).padStart(3, '0')}` : '';
  return (neg ? '-' : '') + (hh > 0 ? `${hh}:${mm}:${ss}` : `${mm}:${ss}`) + frac;
};

/** Wires a sign-in form: calls onReady(session) once signed in. */
export function loginForm(device, onReady) {
  const form = $('login');
  const status = $('loginStatus');
  const show = (signedIn) => {
    form.hidden = signedIn;
    for (const el of document.querySelectorAll('[data-needs-login]')) el.hidden = !signedIn;
  };
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const button = form.querySelector('button[type="submit"]');
    if (button.disabled) return;
    button.disabled = true;
    status.dataset.state = '';
    status.textContent = 'Signing in…';
    try {
      const s = await signIn(device, $('username').value, $('password').value);
      $('password').value = '';
      status.textContent = '';
      show(true);
      onReady(s);
    } catch (err) {
      status.dataset.state = 'error';
      status.textContent = err instanceof TypeError ? 'Cannot reach the server. Check the connection and try again.' : err.message;
    } finally {
      button.disabled = false;
    }
  });
  const s = session();
  show(Boolean(s));
  if (s) onReady(s);
}
