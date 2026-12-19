import { describe, expect, test } from 'bun:test';
import { randomBytes } from 'node:crypto';
import { canonicalMessage, fromBase64, hubKeyFromSeed, newNonce } from '../src/signing';
import { dashedGuid, prepareSubmission, type SegmentMark } from '../src/submit';
import { reference } from './reference';

const key = hubKeyFromSeed(new Uint8Array(randomBytes(32)));
const itemN = '0123456789abcdef0123456789abcdef';
const mark: SegmentMark = { itemId: itemN, startMs: 60_000, endMs: 90_000, category: 'nudity', severity: 2, action: 'skip' };
const direct = { key, fingerprint: `jf:${itemN}`, durationMs: 7_200_000, nowMs: 1_765_000_000_500, nonce: 'n0nce_for-this-test' };
const decode = (b: Uint8Array) => new TextDecoder().decode(b);

/** What the hub's signing.Verify checks, using an independent Ed25519 verifier. */
function hubAccepts(headers: Record<string, string>, body: Uint8Array): boolean {
  const pub = fromBase64(headers['X-Cleanyfin-Key']);
  const message = canonicalMessage('POST', '/api/v1/segments', headers['X-Cleanyfin-Timestamp'], headers['X-Cleanyfin-Nonce'], body);
  return reference.verify(pub, message, fromBase64(headers['X-Cleanyfin-Signature']));
}

describe('direct to the hub (API URL set)', () => {
  const req = prepareSubmission({ apiBase: 'http://hub.lan:8080/', jfBase: 'http://jf.lan:8096', jfToken: 'tok' }, mark, direct);

  test('signed POST to /api/v1/segments with the four headers', () => {
    expect(req.via).toBe('hub');
    expect(req.url).toBe('http://hub.lan:8080/api/v1/segments');
    expect(req.method).toBe('POST');
    expect(Object.keys(req.headers).sort()).toEqual(
      ['Content-Type', 'X-Cleanyfin-Key', 'X-Cleanyfin-Nonce', 'X-Cleanyfin-Signature', 'X-Cleanyfin-Timestamp']);
    expect(req.headers['Content-Type']).toBe('application/json');
    expect(req.headers['X-Cleanyfin-Key']).toBe(key.publicKeyBase64);
    expect(req.headers['X-Cleanyfin-Timestamp']).toBe('1765000000');
    expect(req.headers['X-Cleanyfin-Nonce']).toBe(direct.nonce);
    expect(req.headers['X-Emby-Token']).toBeUndefined();
  });

  test('the body is the hub shape with submitterId = the key id, and the signature covers exactly it', () => {
    expect(decode(req.body)).toBe(
      `{"fingerprint":"jf:${itemN}","durationMs":7200000,"startMs":60000,"endMs":90000,`
      + `"category":"nudity","severity":2,"action":"skip","submitterId":"${key.keyId}"}`);
    expect(hubAccepts(req.headers, req.body)).toBe(true);
    const tampered = new TextEncoder().encode(decode(req.body).replace('"endMs":90000', '"endMs":90001'));
    expect(hubAccepts(req.headers, tampered)).toBe(false);
  });

  test('behind a reverse-proxy prefix the signed path is still the hub route', () => {
    const proxied = prepareSubmission({ apiBase: 'https://example.test/hub', jfBase: '', jfToken: '' }, mark, direct);
    expect(proxied.url).toBe('https://example.test/hub/api/v1/segments');
    expect(hubAccepts(proxied.headers, proxied.body)).toBe(true);
  });

  test('a fresh nonce per submission', () => {
    const a = prepareSubmission({ apiBase: 'http://h', jfBase: '', jfToken: '' }, mark, { ...direct, nonce: newNonce() });
    const b = prepareSubmission({ apiBase: 'http://h', jfBase: '', jfToken: '' }, mark, { ...direct, nonce: newNonce() });
    expect(a.headers['X-Cleanyfin-Nonce']).not.toBe(b.headers['X-Cleanyfin-Nonce']);
    expect(a.headers['X-Cleanyfin-Signature']).not.toBe(b.headers['X-Cleanyfin-Signature']);
  });
});

describe('through the Jellyfin plugin (API URL empty)', () => {
  for (const apiBase of ['', '   ']) {
    test(`apiBase ${JSON.stringify(apiBase)} posts to /Cleanyfin/Segments with the Jellyfin token`, () => {
      const req = prepareSubmission({ apiBase, jfBase: 'http://jf.lan:8096/', jfToken: 'user-token' }, mark, direct);
      expect(req.via).toBe('plugin');
      expect(req.url).toBe('http://jf.lan:8096/Cleanyfin/Segments');
      expect(req.headers).toEqual({ 'Content-Type': 'application/json', 'X-Emby-Token': 'user-token' });
      // The plugin resolves the fingerprint and runtime and signs as the Jellyfin user: no key, id or fingerprint here.
      expect(JSON.parse(decode(req.body))).toEqual({
        ItemId: '01234567-89ab-cdef-0123-456789abcdef', StartMs: 60000, EndMs: 90000, Category: 'nudity', Severity: 2, Action: 'skip',
      });
      expect(decode(req.body)).not.toContain(key.keyId);
    });
  }

  test('ids are passed through in dashed form', () => {
    expect(dashedGuid('0123456789ABCDEF0123456789ABCDEF')).toBe('01234567-89ab-cdef-0123-456789abcdef');
    expect(dashedGuid('01234567-89ab-cdef-0123-456789abcdef')).toBe('01234567-89ab-cdef-0123-456789abcdef');
    expect(dashedGuid('not-an-id')).toBe('not-an-id');
  });
});

// Cross-language check against a running Go hub (server/cmd/api). Skipped unless CLEANYFIN_LIVE_HUB_URL is set.
const live = process.env.CLEANYFIN_LIVE_HUB_URL;
describe.skipIf(!live)('live Go hub', () => {
  test('a PWA-signed segment is stored under the key id; replayed or tampered copies get 401', async () => {
    const liveKey = hubKeyFromSeed(new Uint8Array(randomBytes(32)));
    const fingerprint = `jf:${Buffer.from(randomBytes(16)).toString('hex')}`;
    const req = prepareSubmission({ apiBase: live!, jfBase: '', jfToken: '' }, mark,
      { key: liveKey, fingerprint, durationMs: 7_200_000, nowMs: Date.now(), nonce: newNonce() });
    const send = (body: Uint8Array) => fetch(req.url, { method: 'POST', headers: req.headers, body });

    const created = await send(req.body);
    const stored = await created.json() as { submitterId: string; status: string; fingerprint: string };
    console.log(`pwa -> hub: ${created.status} ${JSON.stringify(stored)}`);
    expect(created.status).toBe(201);
    expect(stored.submitterId).toBe(liveKey.keyId);
    expect(stored.fingerprint).toBe(fingerprint);
    expect(stored.status).toBe('pending');

    const replay = await send(req.body);
    const replayText = await replay.text();
    console.log(`replay -> ${replay.status} ${replayText}`);
    expect(replay.status).toBe(401);
    expect(replayText).toContain('nonce already used');

    const tampered = await send(new TextEncoder().encode(decode(req.body).replace('"endMs":90000', '"endMs":90001')));
    const tamperedText = await tampered.text();
    console.log(`tampered -> ${tampered.status} ${tamperedText}`);
    expect(tampered.status).toBe(401);
    expect(tamperedText).toContain('signature does not verify');
  });
});
