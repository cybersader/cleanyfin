import { afterEach, describe, expect, test } from 'bun:test';
import { createHash, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import {
  SEED_STORAGE_KEY, canonicalMessage, fromBase64, fromHex, hubKeyFromSeed, keyId, loadOrCreateKey, newKey, newNonce,
  publicKeyFromSeed, sha256, sha512, sign, signRequest, toBase64, toBase64Url, toHex, type SeedStore,
} from '../src/signing';
import { reference } from './reference';

const utf8 = (s: string) => new TextEncoder().encode(s);

describe('hashes (FIPS 180-4)', () => {
  test('NIST vectors', () => {
    expect(toHex(sha256(utf8('')))).toBe('e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855');
    expect(toHex(sha256(utf8('abc')))).toBe('ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad');
    expect(toHex(sha512(utf8('abc')))).toBe(
      'ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f');
  });

  test('match the runtime at every padding boundary', () => {
    for (const n of [0, 1, 55, 56, 63, 64, 65, 111, 112, 119, 120, 127, 128, 129, 255, 256, 1000]) {
      const data = new Uint8Array(randomBytes(n));
      expect(toHex(sha256(data))).toBe(createHash('sha256').update(data).digest('hex'));
      expect(toHex(sha512(data))).toBe(createHash('sha512').update(data).digest('hex'));
    }
  });
});

describe('Ed25519 (RFC 8032)', () => {
  // Section 7.1: TEST 1, 2, 3 and SHA(abc).
  const vectors = [
    ['9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60', 'd75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a', '',
      'e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b'],
    ['4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb', '3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c', '72',
      '92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00'],
    ['c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7', 'fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025', 'af82',
      '6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a'],
    ['833fe62409237b9d62ec77587520911e9a759cec1d19755b7da901b96dca3d42', 'ec172b93ad5e563bf4932c70e1245034c35467ef2efd4d64ebf819683467e2bf',
      'ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f',
      'dc2a4459e7369633a52b1bf277839a00201009a3efbf3ecb69bea2186c26b58909351fc9ac90b3ecfdfbc7c66431e0303dca179c138ac17ad9bef1177331a704'],
  ] as const;

  for (const [i, [seed, pub, msg, sig]] of vectors.entries()) {
    test(`vector ${i + 1}`, () => {
      expect(toHex(publicKeyFromSeed(fromHex(seed)))).toBe(pub);
      expect(toHex(sign(fromHex(seed), fromHex(msg)))).toBe(sig);
    });
  }

  test('matches the runtime for random seeds and messages', () => {
    for (let i = 0; i < 24; i++) {
      const seed = new Uint8Array(randomBytes(32));
      const message = new Uint8Array(randomBytes(i * 13));
      expect(toHex(publicKeyFromSeed(seed))).toBe(toHex(reference.publicKey(seed)));
      expect(toHex(sign(seed, message))).toBe(toHex(reference.sign(seed, message)));
    }
  });

  test('refuses a seed of the wrong length', () => {
    expect(() => publicKeyFromSeed(new Uint8Array(31))).toThrow();
  });
});

describe('cleanyfin-request-v1', () => {
  // Signed by the Go reference (server/internal/signing.Sign); tests/Plugin.Tests/SigningTests.cs pins the same.
  const golden = {
    seed: '000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f',
    publicKey: 'A6EHv/POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg=',
    keyId: 'ed25519:56475aa75463474c0285df5dbf2bcab7',
    timestamp: '1765000000',
    nonce: 'AAECAwQFBgcICQoLDA0ODw',
    body: '{"fingerprint":"jf:0123456789abcdef0123456789abcdef","durationMs":7200000,"startMs":60000,"endMs":90000,"category":"nudity","severity":2,"action":"skip","submitterId":"ed25519:56475aa75463474c0285df5dbf2bcab7"}',
    canonical: 'cleanyfin-request-v1\nPOST\n/api/v1/segments\n1765000000\nAAECAwQFBgcICQoLDA0ODw\n4c7d01330328f3a78ecd2d5c53d62b5e31abb8c593f52b3d65422966de3d1018',
    signature: 'g+dUiCeqejoNuXyWIdPLVyNZingj/0+RXkI2cXz+PIAvXtPagn/T/jnhvfClB5IJqMZVG5rrcfnlLVSi8m7+AA==',
  };

  test('canonical message: six lines, no trailing newline', () => {
    const m = new TextDecoder().decode(canonicalMessage('POST', '/api/v1/segments', golden.timestamp, golden.nonce, utf8(golden.body)));
    expect(m).toBe(golden.canonical);
    expect(m.split('\n')).toHaveLength(6);
    expect(m.endsWith('\n')).toBe(false);
  });

  test('matches the Go reference byte for byte', () => {
    const key = hubKeyFromSeed(fromHex(golden.seed));
    expect(key.publicKeyBase64).toBe(golden.publicKey);
    expect(key.keyId).toBe(golden.keyId);
    expect(signRequest(key, 'POST', '/api/v1/segments', utf8(golden.body), 1765000000_999, golden.nonce)).toEqual({
      'X-Cleanyfin-Key': golden.publicKey,
      'X-Cleanyfin-Timestamp': golden.timestamp,
      'X-Cleanyfin-Nonce': golden.nonce,
      'X-Cleanyfin-Signature': golden.signature,
    });
    expect(toBase64(fromBase64(golden.signature))).toBe(golden.signature);
    expect(toBase64Url(fromHex(golden.seed).subarray(0, 16))).toBe(golden.nonce);
  });

  test('key id is ed25519: and 128 bits of SHA-256 of the raw key', () => {
    const key = hubKeyFromSeed(new Uint8Array(randomBytes(32)));
    expect(key.keyId).toMatch(/^ed25519:[0-9a-f]{32}$/);
    expect(keyId(key.publicKey)).toBe(`ed25519:${createHash('sha256').update(key.publicKey).digest('hex').slice(0, 32)}`);
    expect(Buffer.from(key.publicKeyBase64, 'base64')).toEqual(Buffer.from(key.publicKey));
  });

  test('nonces are fresh and in the hub alphabet', () => {
    const nonces = Array.from({ length: 200 }, () => newNonce());
    for (const n of nonces) expect(n).toMatch(/^[A-Za-z0-9_-]{22}$/);
    expect(new Set(nonces).size).toBe(nonces.length);
  });

  test('base64 round-trips every remainder length and refuses sloppy input', () => {
    for (let n = 0; n < 8; n++) {
      const b = new Uint8Array(randomBytes(n));
      expect(toBase64(b)).toBe(Buffer.from(b).toString('base64'));
      expect(fromBase64(toBase64(b))).toEqual(b);
    }
    for (const bad of ['abc', 'ab=c', 'a b=', 'YQ', '-_==']) expect(() => fromBase64(bad)).toThrow();
  });
});

describe('without WebCrypto (plain-http LAN origin)', () => {
  // An insecure origin's `crypto`: getRandomValues only, no `subtle`.
  const real = Object.getOwnPropertyDescriptor(globalThis, 'crypto')!;
  afterEach(() => {
    Object.defineProperty(globalThis, 'crypto', real);
  });

  test('signing never touches crypto.subtle', () => {
    const code = readFileSync(new URL('../src/signing.ts', import.meta.url), 'utf8').replace(/^\s*\/\/.*$/gm, '');
    expect(code).not.toMatch(/\bsubtle\b/);
    const realCrypto = globalThis.crypto;
    const insecure = { getRandomValues: (b: Uint8Array) => realCrypto.getRandomValues(b) };
    Object.defineProperty(globalThis, 'crypto', { configurable: true, value: insecure });
    expect((globalThis.crypto as Crypto).subtle).toBeUndefined();

    const key = loadOrCreateKey({ getItem: () => null, setItem: () => {} });
    const body = utf8('{"x":1}');
    const headers = signRequest(key, 'POST', '/api/v1/segments', body, Date.now(), newNonce());
    const message = canonicalMessage('POST', '/api/v1/segments', headers['X-Cleanyfin-Timestamp'], headers['X-Cleanyfin-Nonce'], body);
    expect(reference.verify(key.publicKey, message, fromBase64(headers['X-Cleanyfin-Signature']))).toBe(true);
  });
});

describe("this browser's key", () => {
  const memory = (): SeedStore & { data: Map<string, string> } => {
    const data = new Map<string, string>();
    return { data, getItem: (k) => data.get(k) ?? null, setItem: (k, v) => void data.set(k, v) };
  };

  test('created once, then reused from storage', () => {
    const store = memory();
    const first = loadOrCreateKey(store);
    expect(fromBase64(store.data.get(SEED_STORAGE_KEY)!)).toHaveLength(32);
    expect(loadOrCreateKey(store).keyId).toBe(first.keyId);
    expect(loadOrCreateKey(store).publicKeyBase64).toBe(first.publicKeyBase64);
  });

  test('New key replaces the stored one', () => {
    const store = memory();
    const first = loadOrCreateKey(store);
    const second = newKey(store);
    expect(second.keyId).not.toBe(first.keyId);
    expect(loadOrCreateKey(store).keyId).toBe(second.keyId);
  });

  test('an unreadable stored seed starts a new key rather than failing', () => {
    const store = memory();
    for (const junk of ['not base64!', toBase64(new Uint8Array(16))]) {
      store.setItem(SEED_STORAGE_KEY, junk);
      const key = loadOrCreateKey(store);
      expect(key.keyId).toMatch(/^ed25519:[0-9a-f]{32}$/);
      expect(fromBase64(store.data.get(SEED_STORAGE_KEY)!)).toHaveLength(32);
    }
  });

  test('the seed comes from the random source', () => {
    const store = memory();
    const key = loadOrCreateKey(store, (b) => b.fill(7));
    expect(toHex(key.seed)).toBe('07'.repeat(32));
  });
});
