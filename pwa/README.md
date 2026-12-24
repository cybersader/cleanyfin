# cleanyfin-pwa

The companion **marking app** — stamp in/out points on what you're watching and
submit them to the cleanyfin API (the SponsorBlock-style separate submission
flow). The app uses Vite and TypeScript and runs with `bun`.

The separate submission flow (R14) and continuous TV playback during capture (R18) refer to the [historical delivery and marking register](../.claude/41-QUESTIONS-RESOLVED.md). The [public R14](../docs/src/content/docs/project/decisions.md) describes signed per-user writes.

## Run

```bash
cd pwa
bun install
bun run dev       # http://localhost:5173
bun run build     # tsc --noEmit && vite build -> dist/
bun run preview   # serve the built dist/
```

## Mark while watching

The top card is the household marking path ([design](../knowledge-base/01-working/marking-foundation-2026-11-24/01-marking-foundation-design.md)):

- **Mark** saves "something around here" with no category; **Language / Violence / Sex / Nudity / Other** save a moment with that hint; **Start … End** saves a span (a category tapped while it is open names the span).
- Each press becomes one [capture-v1](../delivery/schema/capture-v1.schema.json) in this browser's IndexedDB. The position is the session's last report plus the time since `LastPlaybackCheckIn`, and the search window widens by that age. The TV keeps playing.
- **Export captures** downloads a JSON array of captures for the reviewer, who sets exact bounds with `cleanyfin-mark review` (see [delivery/README](../delivery/README.md#marking)). A capture never filters anything by itself.
- Captures stay on the phone until exported; clearing site data deletes them.

**For a household, use the page the Jellyfin plugin serves instead:** `/cleanyfin` on your Jellyfin server. It is the same card, signs in with your Jellyfin account, needs no CORS setting, and sends each press to the household store as it is taken, keeping an offline outbox. This PWA card remains as a standalone export tool; `test/plugin-capture.test.ts` keeps both builders identical. See [plugin/README](../plugin/README.md#household-marking-slice-2).

`bun test` checks the capture builder, session choice and request signing.

## How it works (shared-hub submission)

1. Enter your **Jellyfin** server URL + an access token, optionally the
   **cleanyfin API** URL, then **Connect**.
2. The app polls Jellyfin `GET /Sessions` (header `X-Emby-Token`) once a second,
   finds the session with a `NowPlayingItem`, and shows the live position
   (`PlayState.PositionTicks / 10000` = ms).
3. **Mark IN** / **Mark OUT** capture the current position; pick a category,
   severity, and action; **Submit** sends it one of two ways:
   - **API URL set: straight to the hub, signed.** The body is serialized once
     (`fingerprint`, `durationMs`, `startMs`, `endMs`, `category`, `severity`,
     `action`, `submitterId`), signed with `cleanyfin-request-v1` for
     `POST /api/v1/segments` and sent to `{api}/api/v1/segments` with
     `X-Cleanyfin-Key`, `-Timestamp`, `-Nonce` and `-Signature`.
   - **API URL empty: through your Jellyfin server.** `POST {jellyfin}/Cleanyfin/Segments`
     with your `X-Emby-Token`; the plugin resolves the moviehash from the file and
     signs as your Jellyfin user's own key.

### Your signing key

The hub identifies a contributor by an Ed25519 key, never by a typed name. On first
load this browser makes a 32-byte seed (`crypto.getRandomValues`) and keeps it in
`localStorage` (`cleanyfin.hubSigningSeed.v1`). The **signing key id**
(`ed25519:` + 32 hex characters of SHA-256 of the public key) is shown read-only
with **Copy** (for a moderator's `hubctl … trust`) and **New key** (starts a new
identity; the old id and any trust it earned are no longer used from this browser).
Clearing site data also discards the key.

Signing is plain TypeScript (`src/signing.ts`: SHA-256, SHA-512 and RFC 8032
Ed25519, no dependencies), because on a home LAN the app is often served over
plain HTTP, where browsers do not provide `crypto.subtle`. The tests pin it
to the RFC 8032 vectors, NIST hash vectors, the runtime's own Ed25519 and a request
signed by the Go reference; with `CLEANYFIN_LIVE_HUB_URL` set, `test/submit.test.ts`
also submits to a running hub and checks that replayed and tampered copies get 401.

## Limits

- **CORS:** the browser must be allowed to call both servers cross-origin. The
  cleanyfin API sends permissive CORS headers by default (dev), and Jellyfin's
  CORS policy may need your PWA origin added. If a request fails with a network
  error, that's usually CORS.
- **Fingerprint:** For direct submission the browser requests the moviehash from Jellyfin's `GET /Cleanyfin/Fingerprint?itemId=...`. If unavailable it falls back to `jf:` plus the Jellyfin item ID, which is local to that library. For submission through `POST /Cleanyfin/Segments`, the plugin resolves the fingerprint and duration on the server.
- **Auth token** is kept only in the page (never stored); this is a minimal dev
  tool, not a hardened client. The signing seed *is* stored (in `localStorage`), so
  anything able to run script on this origin can sign as you: serve the app from its
  own origin.
- No service worker / icons yet — it's a "PWA" in the installable-manifest sense
  only for now.
