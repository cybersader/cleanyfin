# cleanyfin-api

The crowdsourced content-segment API — the source-of-truth hub for cleanyfin
(decision R02). The Jellyfin plugin and the marking PWA are thin clients of this
API. It stores and serves **only** timestamps + category metadata (R01), never
audio/video.

Go single static binary, pure-Go SQLite (WAL), configured by env vars.

## Run it

```bash
# from the repo root — the golden path:
docker compose up -d --build          # http://localhost:8080
docker compose logs -f api            # the first lines show the effective config
docker compose down                   # data persists in the cleanyfin-data volume
```

No local Go toolchain needed — the image builds the binaries. Backup = copy the
SQLite file from the `cleanyfin-data` volume.

## Export `.mcf` or Kodi/MPlayer `.edl`

Any client or player can download approved segments for a release fingerprint as
upstream MovieContentFilter 1.1.0 (`.mcf` / WebVTT) or 3-column Kodi/MPlayer `.edl`:

```bash
curl "http://localhost:8080/api/v1/segments/export?fp=osh:0123456789abcdef&format=mcf" -o movie.mcf
curl "http://localhost:8080/api/v1/segments/export?fp=osh:0123456789abcdef&format=edl" -o movie.edl
```

Add `&includePending=true` to include unvetted `pending` rows for review, or
`&curators=<h1,h2>&curatorsOnly=true` to export only segments endorsed by
subscribed R09 curators. Note that mpv uses its own `# mpv EDL v0` format
(rendered by `Cleanyfin.Delivery`), not 3-column Kodi/MPlayer EDL.

## Stand up a read-only mirror in 5 minutes (R03)

A mirror pulls the paged public dumps (`/api/v1/dump`,
`/api/v1/calibrations/dump`, `/api/v1/curators/dump`, and `/api/v1/curators/endorsements/dump`) into a local SQLite WAL database atomically via
`hubctl sync-mirror` and serves reads with `CLEANYFIN_READ_ONLY=true` (all
`POST` write endpoints answer `405` pointing contributors to the upstream hub,
and `/api/v1/stats` reports `mirror` sync freshness):

```bash
# 1. Sync the full dump atomically into ./mirror.db (safe to re-run on a cron/timer):
hubctl sync-mirror -source https://hub.example.com -db ./mirror.db

# 2. Serve the mirror read-only (exact lookups, k-anonymity hash-prefix, MCF/EDL export, and dump all work):
CLEANYFIN_READ_ONLY=true CLEANYFIN_DB=./mirror.db cleanyfin-api
```

Safety guards built into `sync-mirror`:
- If an upstream page fails validation, returns unexpected JSON, or disconnects
  mid-sync, `ReplaceMirrorSegments` rolls back and leaves the previous snapshot untouched.
- Refuses to overwrite a non-mirror hub database unless `-force` is passed.
- Refuses to wipe a populated mirror to 0 rows unless `-allow-empty` is passed.
- Keep the directory containing `CLEANYFIN_DB` writable for SQLite WAL startup/recovery even when `CLEANYFIN_READ_ONLY=true`.

## How a segment gets served

1. A contributor submits a **signed** segment. It is stored as `pending`.
2. A **moderator** approves it. Only `approved` segments are served by default.
3. Anyone with a key can vote. Votes are tallied per key but **never change a
   segment's status**.
4. Taking an approved segment down (to `pending` or `hidden`) is a moderator
   decision, and the hub allows it only once `CLEANYFIN_HIDE_QUORUM` (default 3)
   distinct **verified** keys are downvoting it, with more verified downvotes
   than upvotes. Moderators count as verified. Fresh keys cost nothing, so they
   never count.
5. `hidden` segments are never served, but they stay in the public dump with
   their status so mirrors and curators can apply their own policy.

| Trust | Who | Can |
|---|---|---|
| `new` | any key, by default | submit, vote (recorded, never counted toward quorum) |
| `verified` | set by a moderator | the same, and its votes count toward quorum |
| `banned` | set by a moderator | nothing: writes get 403 |
| `moderator` | `CLEANYFIN_MODERATOR_KEYS` only | change segment status and other keys' trust; its writes use up neither rate limit |

Every status and trust change is recorded in the `moderation_log` table
(actor, from, to, reason, time).

## Signed requests (`cleanyfin-request-v1`)

Reads are public. Every write is signed with an Ed25519 key. The caller's
identity is its key, never a string it claims:

```
submitterId = "ed25519:" + first 32 hex chars of SHA-256(raw 32-byte public key)
```

Send four headers (key and signature in standard, padded base64):

| Header | Value |
|---|---|
| `X-Cleanyfin-Key` | the raw 32-byte Ed25519 public key |
| `X-Cleanyfin-Timestamp` | Unix seconds; must be within 5 minutes of the hub clock |
| `X-Cleanyfin-Nonce` | 16-64 chars of `[A-Za-z0-9_-]`, new for every request |
| `X-Cleanyfin-Signature` | Ed25519 signature of the canonical message below |

The canonical message is six lines joined by `\n`, with no trailing newline:

```
cleanyfin-request-v1
POST
/api/v1/segments/<id>/vote
1766000000
<nonce>
<lowercase hex SHA-256 of the exact request body bytes>
```

The path is the hub route (no query, no reverse-proxy prefix). Unsigned,
malformed, stale, tampered or replayed requests get **401**. A body
`submitterId` is optional; if sent it must equal the signing key's id (else 400).
The reference implementation is `internal/signing` (`Sign`, `Verify`); clients
in other languages follow the spec above, and operators can use `hubctl`.

## Operator quick start

```bash
# 1. Make a moderator key. Keep moderator.pem private: whoever holds it moderates.
go run ./server/cmd/hubctl keygen -out moderator.pem
#    Docker only: docker compose run --rm --entrypoint hubctl api keygen -out /data/moderator.pem
#    (a key in the data volume is included in every backup of that volume)

# 2. Put the printed public key in .env and restart.
echo 'CLEANYFIN_MODERATOR_KEYS=<public key>' >> .env && docker compose up -d

# 3. Review pending submissions, then approve (or hide) them.
curl -s 'http://localhost:8080/api/v1/dump' | jq '.segments[] | select(.status == "pending")'
hubctl send -key moderator.pem POST /api/v1/segments/<id>/status '{"status":"approved"}'
hubctl send -key moderator.pem POST /api/v1/submitters/<key id>/trust '{"trust":"verified"}'
#    Docker only: docker compose exec api hubctl send -key /data/moderator.pem POST ...
```

`hubctl send` defaults to `$CLEANYFIN_HUB` or `http://localhost:8080`, reads a
body from an argument, `@file` or `-` (stdin), and exits 1 on a non-2xx reply.

## Configuration (env)

Malformed values stop startup instead of falling back to a default.

| Var | Default | Meaning |
|---|---|---|
| `CLEANYFIN_ADDR` | `:8080` | listen address |
| `CLEANYFIN_DB` | `/data/cleanyfin.db` | SQLite file path |
| `CLEANYFIN_PORT` | `8080` | (compose) host port to publish |
| `CLEANYFIN_CORS_ORIGIN` | `*` | origin allowed to call the API (the marking PWA) |
| `CLEANYFIN_MODERATOR_KEYS` | empty | comma-separated base64 Ed25519 public keys of moderators; with none, nothing is ever approved |
| `CLEANYFIN_HIDE_QUORUM` | `3` | verified downvoters needed before a moderator can take an approved segment down; `0` waives it |
| `CLEANYFIN_WRITE_RATE_PER_IP` | `30` | signed writes per minute per client address (IPv6 per /64); `0` disables |
| `CLEANYFIN_WRITE_RATE_PER_KEY` | `30` | signed writes per minute per key; `0` disables |
| `CLEANYFIN_MAX_DB_BYTES` | `1073741824` | refuse new segments and votes (507) at this database size; `0` disables |
| `CLEANYFIN_TRUSTED_PROXIES` | empty | CIDRs/IPs of reverse proxies whose `X-Forwarded-For` is believed |
| `CLEANYFIN_READ_ONLY` | `false` | refuse all `POST` write endpoints with `405` (read-only mirror mode) |

The server sets read-header (10 s), read (30 s), write (60 s) and idle (120 s)
timeouts and a 64 KiB header limit.

## API (v1)

| Method + path | Purpose |
|---|---|
| `GET /healthz` | liveness (`ok`) |
| `GET /readyz` | readiness (DB reachable) |
| `GET /api/v1/stats` | segment counts: `segments`, `pending`, `approved`, `hidden`, `visible` (= approved); calibration counts are queried via `/api/v1/calibrations/dump` |
| `GET /api/v1/segments?fp=<fingerprint>` | approved segments for a release fingerprint; add `&includePending=true` for unvetted rows, `&applyCalibration=true` for unambiguous R04 offset links, and `&curators=<h1,h2>[&curatorsOnly=true]` for R09 curator provenance/filtering |
| `GET /api/v1/segments/export?fp=<fingerprint>&format=mcf\|edl` | download direct approved segments as MovieContentFilter 1.1.0 (`.mcf`) or Kodi/MPlayer `.edl`; supports `&includePending=true` (does not auto-apply calibrations) |
| `GET /api/v1/segments/hash/{prefix}` | **k-anonymity** lookup (R08): approved segments for all fingerprints whose SHA-256 hex starts with a 4–16 char `{prefix}`, grouped by fingerprint, so the client filters locally and the server never learns the exact title; supports `?includePending=true` and `&curators=<h1,h2>[&curatorsOnly=true]`. An indexed range query. |
| `GET /api/v1/calibrations?fp=<sourceFp>` | approved R04 release calibration offsets for `<sourceFp>`; supports `&includePending=true` |
| `GET /api/v1/calibrations/hash/{prefix}` | **k-anonymity** lookup (R08) for R04 release calibrations by SHA-256 prefix of `sourceFingerprint` |
| `GET /api/v1/calibrations/dump?cursor=&limit=` | paged public dump of release calibrations (all statuses) |
| `GET /api/v1/curators` | list active (non-banned) R09 curator profiles with approved endorsement counts |
| `GET /api/v1/curators/{ref}` | fetch one active (`verified` or `moderator`) curator profile by handle or `ed25519:` key id |
| `GET /api/v1/curators/dump?cursor=&limit=` | paged public dump of active curator profiles (with trust level) for mirrors |
| `GET /api/v1/curators/endorsements/dump?cursor=&limit=` | paged public dump of active curator endorsements on approved segments for mirrors |
| `POST /api/v1/segments` | signed: submit a segment (stored `pending`, 201; idempotent natural-key retries return 200 with `X-Cleanyfin-Deduplicated: true`) |
| `POST /api/v1/calibrations` | signed: submit a `pending` R04 release offset link (`+/-5m` max offset and runtime delta, `anchorCount >= 2`; idempotent) |
| `POST /api/v1/calibrations/{id}/status` | signed, moderator: `{"status": "pending" \| "approved" \| "hidden", "reason": "..."}` |
| `POST /api/v1/curators/profile` | signed, verified/moderator: register or update the caller's R09 curator profile (`handle` is immutable once set; updates `displayName` and `description`) |
| `POST /api/v1/curators/endorsements` | signed: `{"segmentId":"...","action":"endorse"\|"remove","locked":true\|false}` on approved segments (`endorse` requires verified/moderator; any registered non-banned key can `remove` its own, and moderators can pass `curatorId` with `remove`) |
| `POST /api/v1/segments/{id}/vote` | signed: `{"value": 1}` or `-1`; one vote per key, replaced on revote; returns `votes`, `verifiedUpvotes`, `verifiedDownvotes`, `status` |
| `POST /api/v1/segments/{id}/status` | signed, moderator: `{"status": "pending" \| "approved" \| "hidden", "reason": "..."}`; 409 when quorum is missing |
| `POST /api/v1/submitters/{id}/trust` | signed, moderator: `{"trust": "new" \| "verified" \| "banned", "reason": "..."}` |
| `GET /api/v1/dump?cursor=&limit=` | **public data dump** (R03) for mirrors and federation, one page at a time (below) |

Hidden segments are never served by the lookups. `votes` is the net score from
all non-banned keys and is informational only; `verifiedUpvotes` and
`verifiedDownvotes` count verified or moderator keys at their current trust.

### Submit body

```json
{
  "fingerprint": "osh:0123456789abcdef",
  "durationMs": 7200000,
  "startMs": 723000,
  "endMs": 729000,
  "category": "profanity",
  "severity": 2,
  "action": "mute"
}
```

- `fingerprint`: `osh:` + 16 lowercase hex (OpenSubtitles moviehash) or `jf:` +
  32 lowercase hex (Jellyfin item id), exactly as the plugin computes it (R04).
- `0 < durationMs <= 172800000` (48 h) and `0 <= startMs < endMs <= durationMs`.
- The span `endMs - startMs` is at most 600000 ms (10 min) **and** at most 20% of
  `durationMs`, so one submission cannot skip or mute a whole title.
- `category` ∈ {profanity, sexual_dialogue, sex_scene, nudity, violence, gore,
  disturbing, substance_use, crude} (R05). `action` ∈ {mute, skip, mark} (R06;
  blur/crop schema-reserved, rendered as skip in v1). `severity` ∈ 0–3.
- Unknown fields, trailing data and bodies over 4 KiB are refused. There is no
  free-text field on segments (R01).

### Paged dump

`GET /api/v1/dump` returns `{generatedAtUnix, count, limit, nextCursor,
segments[]}`. Segments of every status, hidden included, come in `id` order,
at most `limit` (1–1000, default 1000) per page. Pass `nextCursor` back as
`?cursor=` until it is empty. Pages use the immutable primary key, so a full
walk sees every segment that existed for the whole walk exactly once.

### Errors

All errors are JSON `{"error": "..."}`: 400 invalid input, 401 missing or bad
signature, 403 banned key or not a moderator, 404 unknown segment, 409 quorum
missing or moderator trust (configuration-managed), 413 body too large, 429 rate
limited (with `Retry-After`), 503 replay cache full (retry), 507 database size
limit reached.

## Upgrading from the unsigned API

- Unsigned writes now get 401. Both the Jellyfin plugin (`POST /Cleanyfin/Segments`
  and Review's **Share accepted marks to hub**) and the standalone PWA sign writes
  with `cleanyfin-request-v1` Ed25519 keys; operators can also contribute and
  moderate through `hubctl`.
- Existing segments keep their stored status, which is `pending`: nothing is
  served until a moderator reviews and approves it. Review them in the dump.
- Old votes from free-form submitter strings still count in `votes` but never
  toward quorum. The old rule that hid any segment at a score of -2 is gone.
- The dump is paged: mirrors must follow `nextCursor`.

## Scope

Built: signed submit (with natural-key deduplication) and vote (Go hub, `hubctl`,
Jellyfin plugin, and standalone PWA), moderator status and trust, the
verified-voter quorum, exact and hash-prefix lookups, R04 release calibration
offset links (with k-anonymity lookup, opt-in fail-safe single-hop application,
and moderation), R09 curator profiles and locks (with k-anonymity subscription
filtering, provenance annotations, and mirror sync), upstream MovieContentFilter
1.1.0 `.mcf` and Kodi/MPlayer `.edl` export, the paged public dumps, read-only
mirror sync (`hubctl sync-mirror` and `CLEANYFIN_READ_ONLY=true`), rate limits,
and a size guard.
