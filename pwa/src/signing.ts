// cleanyfin-request-v1: the hub's request signing (server/internal/signing), in dependency-free TypeScript.
//
// Why no WebCrypto: on a home LAN the app is often served over plain http://192.168.x.x, where
// `crypto.subtle` does not exist at all (only `crypto.getRandomValues` does). So SHA-256, SHA-512 and RFC 8032
// Ed25519 are implemented here, small enough to review, and pinned by the RFC 8032 vectors, NIST hash vectors and
// a Go-reference golden request in test/signing.test.ts. The same code runs in the browser and in `bun test`.
//
// A request is signed over six lines joined by "\n" (no trailing newline):
//   cleanyfin-request-v1, METHOD, hub-routed path, timestamp, nonce, lowercase hex SHA-256 of the body bytes
// and carries X-Cleanyfin-Key / -Timestamp / -Nonce / -Signature (key and signature in standard padded base64).

export const SCHEME = 'cleanyfin-request-v1';
export const SEGMENTS_PATH = '/api/v1/segments';
export const KEY_ID_PREFIX = 'ed25519:';
/** localStorage entry holding this browser's 32-byte signing seed (base64). */
export const SEED_STORAGE_KEY = 'cleanyfin.hubSigningSeed.v1';

export const HEADER_KEY = 'X-Cleanyfin-Key';
export const HEADER_TIMESTAMP = 'X-Cleanyfin-Timestamp';
export const HEADER_NONCE = 'X-Cleanyfin-Nonce';
export const HEADER_SIGNATURE = 'X-Cleanyfin-Signature';

// ---------------------------------------------------------------- encodings

const utf8 = new TextEncoder();

export function toHex(b: Uint8Array): string {
  let s = '';
  for (const x of b) s += x.toString(16).padStart(2, '0');
  return s;
}

export function fromHex(s: string): Uint8Array {
  if (s.length % 2 !== 0 || !/^[0-9a-fA-F]*$/.test(s)) throw new Error('invalid hex');
  const out = new Uint8Array(s.length / 2);
  for (let i = 0; i < out.length; i++) out[i] = parseInt(s.slice(2 * i, 2 * i + 2), 16);
  return out;
}

const B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';

/** Standard RFC 4648 base64 with padding. */
export function toBase64(b: Uint8Array): string {
  let s = '';
  for (let i = 0; i < b.length; i += 3) {
    const n = (b[i] << 16) | ((b[i + 1] ?? 0) << 8) | (b[i + 2] ?? 0);
    s += B64[(n >> 18) & 63] + B64[(n >> 12) & 63];
    s += i + 1 < b.length ? B64[(n >> 6) & 63] : '=';
    s += i + 2 < b.length ? B64[n & 63] : '=';
  }
  return s;
}

/** Strict standard base64 (padded, canonical length); throws on anything else. */
export function fromBase64(s: string): Uint8Array {
  if (s.length % 4 !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(s)) throw new Error('invalid base64');
  const pad = s.endsWith('==') ? 2 : s.endsWith('=') ? 1 : 0;
  const out = new Uint8Array((s.length / 4) * 3 - pad);
  let o = 0;
  for (let i = 0; i < s.length; i += 4) {
    const n = (B64.indexOf(s[i]) << 18) | (B64.indexOf(s[i + 1]) << 12)
      | (Math.max(0, B64.indexOf(s[i + 2])) << 6) | Math.max(0, B64.indexOf(s[i + 3]));
    if (o < out.length) out[o++] = (n >> 16) & 255;
    if (o < out.length) out[o++] = (n >> 8) & 255;
    if (o < out.length) out[o++] = n & 255;
  }
  return out;
}

/** Unpadded base64url, the nonce alphabet [A-Za-z0-9_-]. */
export function toBase64Url(b: Uint8Array): string {
  return toBase64(b).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');
}

function concat(...parts: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let o = 0;
  for (const p of parts) {
    out.set(p, o);
    o += p.length;
  }
  return out;
}

// ---------------------------------------------------------------- hash constants
//
// FIPS 180-4 defines the round constants as the first bits of the fractional parts of the cube roots of the first
// primes, and the initial values from square roots. They are computed here with exact integer roots rather than
// copied as 80 + 64 literals, so a transcription slip is impossible; the NIST vectors in the tests pin the result.

function firstPrimes(n: number): bigint[] {
  const out: bigint[] = [];
  for (let c = 2n; out.length < n; c++) if (out.every((p) => c % p !== 0n)) out.push(c);
  return out;
}

/** floor(n^(1/k)) by Newton's method from above. */
function intRoot(n: bigint, k: bigint): bigint {
  let x = 1n << (BigInt(n.toString(2).length) / k + 1n);
  for (;;) {
    const y = ((k - 1n) * x + n / x ** (k - 1n)) / k;
    if (y >= x) return x;
    x = y;
  }
}

/** The first `bits` bits of frac(p^(1/k)) for each prime. */
function rootFractions(primes: bigint[], k: bigint, bits: bigint): bigint[] {
  const mask = (1n << bits) - 1n;
  return primes.map((p) => intRoot(p << (k * bits), k) & mask);
}

const PRIMES = firstPrimes(80);
const K256 = Uint32Array.from(rootFractions(PRIMES.slice(0, 64), 3n, 32n), Number);
const IV256 = Uint32Array.from(rootFractions(PRIMES.slice(0, 8), 2n, 32n), Number);
const K512 = rootFractions(PRIMES, 3n, 64n);
const IV512 = rootFractions(PRIMES.slice(0, 8), 2n, 64n);

/** Pads a message to whole blocks: 0x80, zeros, then the bit length big-endian in the last `lenBytes` bytes. */
function mdPad(data: Uint8Array, block: number, lenBytes: number): Uint8Array {
  const total = Math.ceil((data.length + 1 + lenBytes) / block) * block;
  const out = new Uint8Array(total);
  out.set(data);
  out[data.length] = 0x80;
  let bits = BigInt(data.length) * 8n;
  for (let i = total - 1; bits > 0n; i--, bits >>= 8n) out[i] = Number(bits & 255n);
  return out;
}

// ---------------------------------------------------------------- SHA-256 (FIPS 180-4, section 6.2)

export function sha256(data: Uint8Array): Uint8Array {
  const m = mdPad(data, 64, 8);
  const h = Uint32Array.from(IV256);
  const w = new Uint32Array(64);
  const rotr = (x: number, n: number) => (x >>> n) | (x << (32 - n));
  for (let off = 0; off < m.length; off += 64) {
    for (let t = 0; t < 16; t++) {
      const i = off + 4 * t;
      w[t] = (m[i] << 24) | (m[i + 1] << 16) | (m[i + 2] << 8) | m[i + 3];
    }
    for (let t = 16; t < 64; t++) {
      const s0 = rotr(w[t - 15], 7) ^ rotr(w[t - 15], 18) ^ (w[t - 15] >>> 3);
      const s1 = rotr(w[t - 2], 17) ^ rotr(w[t - 2], 19) ^ (w[t - 2] >>> 10);
      w[t] = w[t - 16] + s0 + w[t - 7] + s1;
    }
    let [a, b, c, d, e, f, g, hh] = h;
    for (let t = 0; t < 64; t++) {
      const t1 = (hh + (rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25)) + ((e & f) ^ (~e & g)) + K256[t] + w[t]) >>> 0;
      const t2 = ((rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c))) >>> 0;
      hh = g;
      g = f;
      f = e;
      e = (d + t1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (t1 + t2) >>> 0;
    }
    h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
  }
  const out = new Uint8Array(32);
  for (let i = 0; i < 8; i++) {
    out[4 * i] = h[i] >>> 24;
    out[4 * i + 1] = h[i] >>> 16;
    out[4 * i + 2] = h[i] >>> 8;
    out[4 * i + 3] = h[i];
  }
  return out;
}

// ---------------------------------------------------------------- SHA-512 (FIPS 180-4, section 6.4)
//
// 64-bit words as BigInt kept below 2^64 with asUintN. Only short inputs (a seed, a canonical request) are hashed,
// so clarity wins over speed here.

export function sha512(data: Uint8Array): Uint8Array {
  const u64 = (x: bigint) => BigInt.asUintN(64, x);
  const rotr = (x: bigint, n: bigint) => u64((x >> n) | (x << (64n - n)));
  const m = mdPad(data, 128, 16);
  const h = IV512.slice();
  const w: bigint[] = new Array(80);
  for (let off = 0; off < m.length; off += 128) {
    for (let t = 0; t < 16; t++) {
      let v = 0n;
      for (let j = 0; j < 8; j++) v = (v << 8n) | BigInt(m[off + 8 * t + j]);
      w[t] = v;
    }
    for (let t = 16; t < 80; t++) {
      const s0 = rotr(w[t - 15], 1n) ^ rotr(w[t - 15], 8n) ^ (w[t - 15] >> 7n);
      const s1 = rotr(w[t - 2], 19n) ^ rotr(w[t - 2], 61n) ^ (w[t - 2] >> 6n);
      w[t] = u64(w[t - 16] + s0 + w[t - 7] + s1);
    }
    let [a, b, c, d, e, f, g, hh] = h;
    for (let t = 0; t < 80; t++) {
      const t1 = u64(hh + (rotr(e, 14n) ^ rotr(e, 18n) ^ rotr(e, 41n)) + ((e & f) ^ (u64(~e) & g)) + K512[t] + w[t]);
      const t2 = u64((rotr(a, 28n) ^ rotr(a, 34n) ^ rotr(a, 39n)) + ((a & b) ^ (a & c) ^ (b & c)));
      hh = g;
      g = f;
      f = e;
      e = u64(d + t1);
      d = c;
      c = b;
      b = a;
      a = u64(t1 + t2);
    }
    [a, b, c, d, e, f, g, hh].forEach((v, i) => { h[i] = u64(h[i] + v); });
  }
  const out = new Uint8Array(64);
  h.forEach((v, i) => {
    for (let j = 7; j >= 0; j--, v >>= 8n) out[8 * i + j] = Number(v & 255n);
  });
  return out;
}

// ---------------------------------------------------------------- Ed25519 (RFC 8032)
//
// Same structure as the plugin's C# signer (plugin/Signing/Ed25519.cs) and TweetNaCl: a field element of
// GF(2^255 - 19) is 16 limbs of 16 bits (radix 2^16) in a Float64Array. Every intermediate stays an exact integer
// below 2^53. Points are extended coordinates (X, Y, Z, T). The scalar multiplication is a Montgomery ladder with
// a branch-free conditional swap over all 256 bits.

type Fe = Float64Array;
type Point = [Fe, Fe, Fe, Fe];

const fe = (limbs?: ArrayLike<number>): Fe => {
  const r = new Float64Array(16);
  if (limbs) r.set(limbs);
  return r;
};

/** 2d, with d = -121665/121666 the curve constant. */
const D2 = fe([0xf159, 0x26b2, 0x9b94, 0xebd6, 0xb156, 0x8283, 0x149a, 0x00e0,
  0xd130, 0xeef3, 0x80f2, 0x198e, 0xfce7, 0x56df, 0xd9dc, 0x2406]);
/** The base point B (y = 4/5). */
const BX = fe([0xd51a, 0x8f25, 0x2d60, 0xc956, 0xa7b2, 0x9525, 0xc760, 0x692c,
  0xdc5c, 0xfdd6, 0xe231, 0xc0a4, 0x53fe, 0xcd6e, 0x36d3, 0x2169]);
const BY = fe([0x6658, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666,
  0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666]);
/** L = 2^252 + 27742317777372353535851937790883648493, the order of B, little-endian bytes. */
const L = new Float64Array([0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58, 0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
  0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10]);

/** Carries each limb into 16 bits; the carry out of the top limb re-enters limb 0 times 38 (2^256 = 38 mod p). */
function carry(o: Fe): void {
  for (let i = 0; i < 16; i++) {
    const c = Math.floor(o[i] / 65536);
    o[i] -= c * 65536;
    if (i < 15) o[i + 1] += c;
    else o[0] += 38 * c;
  }
}

/** Swaps p and q when b is 1, keeps them when b is 0, without branching on b. */
function select(p: Fe, q: Fe, b: number): void {
  const mask = ~(b - 1);
  for (let i = 0; i < 16; i++) {
    const t = mask & (p[i] ^ q[i]);
    p[i] ^= t;
    q[i] ^= t;
  }
}

/** The canonical 32-byte little-endian encoding (fully reduced mod p). */
function pack(o: Uint8Array, n: Fe): void {
  const t = fe(n);
  carry(t);
  carry(t);
  carry(t);
  const m = fe();
  for (let pass = 0; pass < 2; pass++) {
    // m = t - p with borrows; keep m only if it did not go negative.
    m[0] = t[0] - 0xffed;
    for (let i = 1; i < 15; i++) {
      m[i] = t[i] - 0xffff - ((m[i - 1] >> 16) & 1);
      m[i - 1] &= 0xffff;
    }
    m[15] = t[15] - 0x7fff - ((m[14] >> 16) & 1);
    const borrow = (m[15] >> 16) & 1;
    m[14] &= 0xffff;
    select(t, m, 1 - borrow);
  }
  for (let i = 0; i < 16; i++) {
    o[2 * i] = t[i] & 0xff;
    o[2 * i + 1] = t[i] >> 8;
  }
}

function parity(a: Fe): number {
  const d = new Uint8Array(32);
  pack(d, a);
  return d[0] & 1;
}

function add(o: Fe, a: Fe, b: Fe): void {
  for (let i = 0; i < 16; i++) o[i] = a[i] + b[i];
}

function sub(o: Fe, a: Fe, b: Fe): void {
  for (let i = 0; i < 16; i++) o[i] = a[i] - b[i];
}

/** o = a * b mod p: schoolbook product into 31 limbs, the top 15 folded down times 38. */
function mul(o: Fe, a: Fe, b: Fe): void {
  const t = new Float64Array(31);
  for (let i = 0; i < 16; i++) for (let j = 0; j < 16; j++) t[i + j] += a[i] * b[j];
  for (let i = 0; i < 15; i++) t[i] += 38 * t[i + 16];
  for (let i = 0; i < 16; i++) o[i] = t[i];
  carry(o);
  carry(o);
}

/** o = 1/i = i^(p-2) mod p; p - 2 = 2^255 - 21 has every bit 253..0 set except bits 2 and 4. */
function invert(o: Fe, i: Fe): void {
  const c = fe(i);
  for (let a = 253; a >= 0; a--) {
    mul(c, c, c);
    if (a !== 2 && a !== 4) mul(c, c, i);
  }
  o.set(c);
}

/** p = p + q (unified extended-coordinate addition, also valid for doubling). */
function pointAdd(p: Point, q: Point): void {
  const a = fe(), b = fe(), c = fe(), d = fe(), t = fe(), e = fe(), f = fe(), g = fe(), h = fe();
  sub(a, p[1], p[0]); sub(t, q[1], q[0]); mul(a, a, t); // A = (Y1 - X1)(Y2 - X2)
  add(b, p[0], p[1]); add(t, q[0], q[1]); mul(b, b, t); // B = (Y1 + X1)(Y2 + X2)
  mul(c, p[3], q[3]); mul(c, c, D2); // C = T1 * 2d * T2
  mul(d, p[2], q[2]); add(d, d, d); // D = 2 * Z1 * Z2
  sub(e, b, a); sub(f, d, c); add(g, d, c); add(h, b, a); // E, F, G, H
  mul(p[0], e, f); mul(p[1], h, g); mul(p[2], g, f); mul(p[3], e, h);
}

/** [s]B. Invariant q = p + B; bit 0: (p, q) <- (2p, p + q), bit 1: (p, q) <- (p + q, 2q), via swaps. */
function scalarMultBase(s: Uint8Array): Point {
  const q: Point = [fe(BX), fe(BY), fe([1]), fe()];
  mul(q[3], BX, BY);
  const p: Point = [fe(), fe([1]), fe([1]), fe()];
  for (let i = 255; i >= 0; i--) {
    const bit = (s[i >> 3] >> (i & 7)) & 1;
    for (let k = 0; k < 4; k++) select(p[k], q[k], bit);
    pointAdd(q, p);
    pointAdd(p, p);
    for (let k = 0; k < 4; k++) select(p[k], q[k], bit);
  }
  return p;
}

/** RFC 8032 point encoding: y little-endian with the parity of x in the top bit. */
function encodePoint(r: Uint8Array, p: Point): void {
  const zi = fe(), x = fe(), y = fe();
  invert(zi, p[2]);
  mul(x, p[0], zi);
  mul(y, p[1], zi);
  pack(r, y);
  r[31] ^= parity(x) << 7;
}

/** Writes x mod L (64 signed byte-sized limbs) to r as 32 little-endian bytes. */
function modL(r: Uint8Array, x: Float64Array): void {
  for (let i = 63; i >= 32; i--) {
    let c = 0;
    let j = i - 32;
    for (; j < i - 12; j++) {
      x[j] += c - 16 * x[i] * L[j - (i - 32)];
      c = Math.floor((x[j] + 128) / 256);
      x[j] -= c * 256;
    }
    x[j] += c;
    x[i] = 0;
  }
  let c = 0;
  for (let j = 0; j < 32; j++) {
    x[j] += c - (x[31] >> 4) * L[j];
    c = x[j] >> 8;
    x[j] &= 255;
  }
  for (let j = 0; j < 32; j++) x[j] -= c * L[j];
  for (let i = 0; i < 32; i++) {
    x[i + 1] += x[i] >> 8;
    r[i] = x[i] & 255;
  }
}

function reduceModL(h: Uint8Array): Uint8Array {
  const r = new Uint8Array(32);
  modL(r, Float64Array.from(h));
  return r;
}

/** SHA-512 of the seed with the low half clamped into the secret scalar. */
function expandSeed(seed: Uint8Array): Uint8Array {
  if (seed.length !== 32) throw new Error('an Ed25519 seed is 32 bytes');
  const h = sha512(seed);
  h[0] &= 248;
  h[31] &= 127;
  h[31] |= 64;
  return h;
}

/** The 32-byte public key for a 32-byte seed (RFC 8032 section 5.1.5). */
export function publicKeyFromSeed(seed: Uint8Array): Uint8Array {
  const a = new Uint8Array(32);
  encodePoint(a, scalarMultBase(expandSeed(seed).subarray(0, 32)));
  return a;
}

/** The 64-byte signature of `message` (RFC 8032 section 5.1.6). */
export function sign(seed: Uint8Array, message: Uint8Array): Uint8Array {
  const h = expandSeed(seed); // s = h[0..32] (clamped), prefix = h[32..64]
  const pub = new Uint8Array(32);
  encodePoint(pub, scalarMultBase(h.subarray(0, 32)));
  const r = reduceModL(sha512(concat(h.subarray(32, 64), message))); // r = H(prefix || M) mod L
  const sig = new Uint8Array(64);
  encodePoint(sig.subarray(0, 32), scalarMultBase(r)); // R = [r]B
  const k = reduceModL(sha512(concat(sig.subarray(0, 32), pub, message))); // k = H(R || A || M) mod L
  const x = new Float64Array(64);
  for (let i = 0; i < 32; i++) x[i] = r[i];
  for (let i = 0; i < 32; i++) for (let j = 0; j < 32; j++) x[i + j] += k[i] * h[j];
  modL(sig.subarray(32, 64), x); // S = (r + k * s) mod L
  h.fill(0);
  return sig;
}

// ---------------------------------------------------------------- cleanyfin-request-v1

/** "ed25519:" and the first 32 hex characters of SHA-256 of the raw public key. */
export function keyId(publicKey: Uint8Array): string {
  return KEY_ID_PREFIX + toHex(sha256(publicKey)).slice(0, 32);
}

/** The exact bytes signed for one request. */
export function canonicalMessage(method: string, path: string, timestamp: string, nonce: string, body: Uint8Array): Uint8Array {
  return utf8.encode([SCHEME, method, path, timestamp, nonce, toHex(sha256(body))].join('\n'));
}

export type RandomFill = (b: Uint8Array) => Uint8Array;
const systemRandom: RandomFill = (b) => crypto.getRandomValues(b);

/** 16 random bytes as 22 characters of base64url: inside the hub's 16-64 [A-Za-z0-9_-]. */
export function newNonce(random: RandomFill = systemRandom): string {
  return toBase64Url(random(new Uint8Array(16)));
}

export interface HubKey {
  seed: Uint8Array;
  publicKey: Uint8Array;
  /** Standard padded base64 of the raw public key, as sent in X-Cleanyfin-Key. */
  publicKeyBase64: string;
  keyId: string;
}

export function hubKeyFromSeed(seed: Uint8Array): HubKey {
  const publicKey = publicKeyFromSeed(seed);
  return { seed, publicKey, publicKeyBase64: toBase64(publicKey), keyId: keyId(publicKey) };
}

/** The four signature headers for one request. `path` is the route the hub sees, `body` the exact bytes sent. */
export function signRequest(key: HubKey, method: string, path: string, body: Uint8Array, nowMs: number, nonce: string): Record<string, string> {
  const timestamp = String(Math.floor(nowMs / 1000));
  const signature = sign(key.seed, canonicalMessage(method, path, timestamp, nonce, body));
  return {
    [HEADER_KEY]: key.publicKeyBase64,
    [HEADER_TIMESTAMP]: timestamp,
    [HEADER_NONCE]: nonce,
    [HEADER_SIGNATURE]: toBase64(signature),
  };
}

// ---------------------------------------------------------------- this browser's key

export type SeedStore = Pick<Storage, 'getItem' | 'setItem'>;

/** A new random key, saved in place of any previous one. The old key id is gone for good. */
export function newKey(store: SeedStore, random: RandomFill = systemRandom): HubKey {
  const seed = random(new Uint8Array(32));
  store.setItem(SEED_STORAGE_KEY, toBase64(seed));
  return hubKeyFromSeed(seed);
}

/** This browser's key: the saved seed, or a new one if none is saved (or the saved one is not 32 bytes). */
export function loadOrCreateKey(store: SeedStore, random: RandomFill = systemRandom): HubKey {
  const saved = store.getItem(SEED_STORAGE_KEY);
  if (saved) {
    try {
      const seed = fromBase64(saved);
      if (seed.length === 32) return hubKeyFromSeed(seed);
    } catch {
      // fall through: an unreadable seed cannot be recovered, so start a new identity
    }
  }
  return newKey(store, random);
}
