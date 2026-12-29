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

/** The original, through Jellyfin's ordinary static stream. A video element cannot send headers, so the token rides in ApiKey. */
export function streamUrl(itemId) {
  const s = session();
  return `${BASE}/Videos/${itemId}/stream?static=true&mediaSourceId=${itemId}&ApiKey=${encodeURIComponent(s?.token ?? '')}`;
}

/** Safari, and every browser on an iPhone or iPad. They stay black on a Matroska file without reporting an error. */
const APPLE = navigator.vendor === 'Apple Computer, Inc.';
const HLS = 'application/vnd.apple.mpegurl';
const STALLED_MS = 25_000;
const READY_BEFORE_S = 10;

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
  let now = null; // { itemId, startS, converted, url, pieces, readyFrom }
  let stall = null;
  const player = { failure: null, load, unload };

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

  /** The converted stream's pieces, as [start in seconds, address]. */
  async function readPieces(url) {
    const lines = async (at) => (await (await fetch(at)).text()).split('\n').map((l) => l.trim());
    const list = new URL((await lines(url)).find((l) => l && !l.startsWith('#')), url).href;
    const pieces = [];
    let start = 0; let length = 0;
    for (const l of await lines(list)) {
      if (l.startsWith('#EXTINF:')) length = Number.parseFloat(l.slice(8));
      else if (l && !l.startsWith('#')) { pieces.push([start, new URL(l, list).href]); start += length; }
    }
    return pieces;
  }

  /**
   * Jellyfin converts forwards from the piece last asked for, so dragging a start earlier would restart it for every
   * second passed. Asking once for a piece well before the picture on screen has that stretch ready.
   */
  async function readyBefore(t) {
    if (!now?.converted || !now.url || player.failure || (t >= now.readyFrom + 2 && t < now.readyFrom + 120)) return;
    const mine = now;
    const from = Math.max(0, t - READY_BEFORE_S);
    if (from === mine.readyFrom) return;
    mine.readyFrom = from;
    try {
      mine.pieces ??= readPieces(new URL(mine.url, location.href).href);
      const piece = (await mine.pieces).findLast(([start]) => start <= from);
      if (piece && mine === now && mine.readyFrom === from) await (await fetch(piece[1])).arrayBuffer();
    } catch { /* only means that dragging earlier is slower */ }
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
    now = { itemId, startS: Math.max(0, startS), converted: false, url: null, pieces: null, readyFrom: Infinity };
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

  video.addEventListener('error', (e) => {
    clearTimeout(stall);
    if (!now || convertInstead()) { e.stopImmediatePropagation(); return; }
    player.failure ??= 'format';
  });
  // Some browsers play the sound of a file whose picture they cannot decode.
  video.addEventListener('loadeddata', (e) => {
    if (!now || video.videoWidth > 0) return;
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
  video.addEventListener('seeked', () => void readyBefore(video.currentTime));
  window.addEventListener('pagehide', stopConverting);
  return player;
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
