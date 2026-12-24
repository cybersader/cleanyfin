# cleanyfin-api

The Cleanyfin Hub stores community filter metadata, release links, calibrations and moderation records. It never receives audio, video or subtitle text (R01). The server runs as a single Go binary with pure-Go SQLite in WAL mode. This guide describes `main`; see the [release comparison](../README.md#whats-shipped) before using a released image.

## Run it

```bash
# from the repo root — the golden path:
docker compose up -d --build          # http://localhost:8080
docker compose logs -f api            # the first lines show the effective config
docker compose down                   # data persists in the cleanyfin-data volume
```

The image builds both binaries. The container runs as UID and GID 10001 with
an immutable root filesystem. Keep the data volume writable by that user.

### Use the Web UI

Open `http://localhost:8080/`. **Overview and Lookup** shows Hub status and lets you find and export segments. **Curators** lists curator profiles. **Console** signs requests in the browser, including votes and moderator actions. The standalone PWA submits segments. Vote in the plugin's Review page, the Hub console or a signed API client such as `hubctl`.

### Back up a running Hub

Use `hubctl backup -db /data/cleanyfin.db -out /backups/cleanyfin-backup.db`
with a new path in a writable backup directory. The default Compose file mounts
only `/data`, so mount a separate backup directory or copy a snapshot out of
`/data` for off-host storage. SQLite `VACUUM INTO` includes committed changes
from the write-ahead log. The command checks the snapshot with `PRAGMA
integrity_check` before publishing it and refuses to overwrite existing files.
Protect snapshots like the live database: they contain private moderation records.
Restore into a fresh directory without stale WAL or shared-memory files, and
reapply any takedowns issued since the snapshot before serving requests.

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

For automatic sync, run this from the repository root:

```bash
CLEANYFIN_MIRROR_SOURCE=https://hub.example.com docker compose -f docker-compose.mirror.yml up -d --build
```

The [mirror Compose file](../docker-compose.mirror.yml) sets `CLEANYFIN_READ_ONLY=true`, which is required when `CLEANYFIN_MIRROR_SOURCE` is set. The server syncs at startup and then every `CLEANYFIN_MIRROR_INTERVAL` (default `15m`, minimum `1m`). Check `mirror` in `/api/v1/stats` for freshness. A failed sync retains the previous snapshot. Read-only Hubs refuse writes with `405`.

Mirrors page through `/api/v1/dump?publishedOnly=true`, `/api/v1/calibrations/dump`, `/api/v1/calibrations/v2/dump`, `/api/v1/releases/title/dump`, `/api/v1/curators/dump` and `/api/v1/curators/endorsements/dump`. For a one-time or externally scheduled sync, use the installed binaries instead:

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
- Refuses unexpected empty snapshots unless `-allow-empty` is passed. The same
  upstream can clear the final segment if its empty published dump explicitly
  reports takedowns. Calibration and curator safeguards still apply.
- Keep the directory containing `CLEANYFIN_DB` writable for SQLite WAL startup/recovery even when `CLEANYFIN_READ_ONLY=true`.

## How a segment gets served

1. A contributor submits a **signed** segment. It is stored as `pending`.
2. A **moderator** approves it. Only `approved` segments are served by default.
3. Anyone with a key can vote. Votes are tallied per key but **never change a
   segment's status**.
4. In ordinary moderation, moving an approved segment to `pending` or `hidden` is a moderator
   decision, and the hub allows it only once `CLEANYFIN_HIDE_QUORUM` (default 3)
   distinct **verified** keys are downvoting it, with more verified downvotes
   than upvotes. Moderators count as verified. Fresh keys cost nothing, so they
   never count.
5. `hidden` segments disappear from lookups but stay in the public dump.
6. For [permanent emergency or DMCA removals](#release-moderation-and-emergency-removal), moderators use signed `POST /api/v1/takedowns`. This bypasses quorum, deletes the selected segments and blocks resubmission of those exact intervals.

| Trust | Who | Can |
|---|---|---|
| `new` | any key, by default | submit on open Hubs, vote (recorded, never counted toward quorum) |
| `verified` | set by a moderator | submit on open or verified-only Hubs and cast votes that count toward quorum |
| `banned` | set by a moderator | nothing: writes get 403 |
| `moderator` | `CLEANYFIN_MODERATOR_KEYS` only | change segment status and other keys' trust; its writes use up neither rate limit |

Every status and trust change is recorded in the `moderation_log` table
(actor, from, to, reason, time).

## Signed requests (`cleanyfin-request-v1`)

Reads are public except for the private moderation log. That read and every write require an Ed25519 signature. The caller's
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

From the repository root, generate a moderator key outside the checkout. Keep the private file safe. Anyone with it can moderate the Hub.

```bash
key="$HOME/cleanyfin-moderator.pem"
go -C server run ./cmd/hubctl keygen -out "$key"
```

Set `CLEANYFIN_MODERATOR_KEYS` in the root `.env` to the printed base64 public key, preserving any existing moderators in the comma-separated list. Restart the service, inspect pending segments, and replace the quoted placeholders below with the segment ID and contributor key ID you have reviewed. Approving a segment and verifying a contributor are separate decisions.

```bash
docker compose up -d
curl -s 'http://localhost:8080/api/v1/dump' | jq '.segments[] | select(.status == "pending")'
go -C server run ./cmd/hubctl send -key "$key" POST '/api/v1/segments/<id>/status' '{"status":"approved"}'
go -C server run ./cmd/hubctl send -key "$key" POST '/api/v1/submitters/<key-id>/trust' '{"trust":"verified"}'
```

If `hubctl` is installed, use it in place of `go -C server run ./cmd/hubctl`. The Docker image also includes `hubctl`. Keep private keys out of shared data volumes and their backups.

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
| `CLEANYFIN_SUBMISSION_POLICY` | `open` | `verified` restricts segment, title-link and v1/v2 calibration submissions to verified contributors and moderators. Voting and curator permissions do not change. |
| `CLEANYFIN_HIDE_QUORUM` | `3` | verified downvoters required for ordinary status changes away from approved; `0` waives quorum |
| `CLEANYFIN_WRITE_RATE_PER_IP` | `30` | signed writes per minute per client address (IPv6 per /64 plus four times that limit per /48); `0` disables |
| `CLEANYFIN_WRITE_RATE_PER_KEY` | `30` | signed writes per minute per key; `0` disables |
| `CLEANYFIN_MAX_DB_BYTES` | `1073741824` | refuse new segments and votes (507) at this database size; `0` disables |
| `CLEANYFIN_TRUSTED_PROXIES` | empty | CIDRs/IPs of reverse proxies whose `X-Forwarded-For` is believed |
| `CLEANYFIN_READ_ONLY` | `false` | refuse all `POST` write endpoints with `405` (read-only mirror mode) |
| `CLEANYFIN_MIRROR_SOURCE` | empty | Upstream Hub URL for automatic sync. Requires read-only mode. |
| `CLEANYFIN_MIRROR_INTERVAL` | `15m` | Go duration between automatic syncs, at least `1m`. |

The server sets read-header (10 s), read (30 s), write (60 s) and idle (120 s)
timeouts and a 64 KiB header limit.

## Private Movie Catalog and lookup privacy

`GET /api/v1/catalog` is a public full download and accepts no query parameters. It lists `osh:` releases that have both approved title links and approved segments, with durations, segment counts by category and external title IDs. Clients match their own library locally without sending a title query. Save the response ETag and send it as `If-None-Match` to get `304 Not Modified` when unchanged.

The plugin's ordinary segment reads send five hex characters of a SHA-256 hash and filter the bucket locally. A small bucket may still identify a release. Exact lookups and exports disclose the requested fingerprint. Sharing segments, linking a title and submitting calibrations intentionally publish exact release identifiers. A signed `POST /api/v1/releases/title` links a fingerprint and duration to a `tmdb_movie`, `imdb` or `wikidata` ID. Under the `verified` submission policy only verified contributors and moderators may submit links. A moderator must approve the link before it appears in the catalog.

## API (v1)

| Method + path | Purpose |
|---|---|
| `GET /healthz` | liveness (`ok`) |
| `GET /readyz` | readiness (DB reachable) |
| `GET /api/v1/stats` | segment counts: `segments`, `pending`, `approved`, `hidden`, `visible` (= approved); calibration counts are queried via `/api/v1/calibrations/dump` |
| `GET /api/v1/catalog` | Download the entire public catalog with ETag revalidation. |
| `POST /api/v1/releases/title` | Submit a signed, pending title link with `fingerprint`, `durationMs`, `scheme` and `externalId`. |
| `POST /api/v1/releases/title/{id}/status` | A moderator signs a title-link status change. |
| `GET /api/v1/releases/title/dump?cursor=&limit=` | Page through title links for mirror sync. |
| `GET /api/v1/segments?fp=<fingerprint>` | approved segments for a release fingerprint; add `&includePending=true` for unvetted rows, `&applyCalibration=true` for unambiguous R04 offset links, and `&curators=<h1,h2>[&curatorsOnly=true]` for R09 curator provenance/filtering |
| `GET /api/v1/segments/export?fp=<fingerprint>&format=mcf\|edl` | download direct approved segments as MovieContentFilter 1.1.0 (`.mcf`) or Kodi/MPlayer `.edl`; supports `&includePending=true` (does not auto-apply calibrations) |
| `GET /api/v1/segments/hash/{prefix}` | **k-anonymity** lookup (R08): approved segments for all fingerprints whose SHA-256 hex starts with a 4–16 char `{prefix}`, grouped by fingerprint, so the client filters locally; supports `?includePending=true` and `&curators=<h1,h2>[&curatorsOnly=true]`. An indexed range query. |
| `GET /api/v1/calibrations?fp=<sourceFp>` | approved R04 release calibration offsets for `<sourceFp>`; supports `&includePending=true` |
| `GET /api/v1/calibrations/hash/{prefix}` | **k-anonymity** lookup (R08) for R04 release calibrations by SHA-256 prefix of `sourceFingerprint` |
| `GET /api/v1/calibrations/dump?cursor=&limit=` | paged public dump of release calibrations (all statuses) |
| `GET /api/v1/calibrations/v2?fp=<sourceFp>` | Look up approved affine or piecewise timing maps for an exact source fingerprint. |
| `GET /api/v1/calibrations/v2/hash/{prefix}` | Fetch a bucket of v2 maps by source hash prefix. Both v2 lookup routes accept `includePending=true`. |
| `GET /api/v1/calibrations/v2/dump?cursor=&limit=` | Page through v2 timing maps for mirror sync. |
| `POST /api/v1/calibrations/v2` | Submit a signed, pending timing map with one or more intervals. |
| `POST /api/v1/calibrations/v2/{id}/status` | A moderator signs a v2 calibration status change. |
| `GET /api/v1/curators` | list active (non-banned) R09 curator profiles with approved endorsement counts |
| `GET /api/v1/curators/{ref}` | fetch one active (`verified` or `moderator`) curator profile by handle or `ed25519:` key id |
| `GET /api/v1/curators/dump?cursor=&limit=` | paged public dump of active curator profiles (with trust level) for mirrors |
| `GET /api/v1/curators/endorsements/dump?cursor=&limit=` | paged public dump of active curator endorsements on approved segments for mirrors |
| `POST /api/v1/segments` | signed: submit a segment (stored `pending`, 201; idempotent natural-key retries return 200 with `X-Cleanyfin-Deduplicated: true`) |
| `POST /api/v1/segments/batch` | signed: submit 1 to 200 segments in a single request (256 KiB maximum) |
| `POST /api/v1/releases/{fingerprint}/status` | signed, moderator: approve or hide matching segments in one transaction |
| `POST /api/v1/takedowns` | signed, moderator: permanently remove specified segments or all current segments on a release |
| `GET /api/v1/moderation/log?limit=100&afterSeq=0` | signed, moderator: read private entries in sequence order and use `nextAfterSeq` to continue |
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

### Batch submissions and pending limits

Sign the exact JSON body `{"segments":[...]}` once. Each array entry uses the
single-segment fields. The response includes `submitted`, `duplicates`,
`rejected` and ordered `results` with a zero-based `index`, numeric HTTP `status`
and either `id` or `error`. The Hub returns 201 if any row was created, 200 if
there were only duplicates or duplicates with errors, and a rejection status
if all rows failed. Inspect every result before marking the release shared.

New keys can have up to 600 pending rows across three distinct releases. A
calibration counts against its source release. Title links also count toward pending limits. Retries of an existing row do
not consume quota. Moderating pending rows frees space. Verified contributors
and moderators are exempt from these pending limits.

### Release moderation and emergency removal

Send `{"status":"approved","fromStatus":"pending","reason":"reviewed"}` to
the release status endpoint. Use `hidden` to hide instead. Omitting `fromStatus`
targets every status, including hidden rows. If any approved segment lacks
quorum for hiding, the whole operation returns 409 without changing any rows.

For emergency or DMCA section 512 removals, sign `POST /api/v1/takedowns` with `segmentIds` (1 to 200 unique
IDs) or a `fingerprint`, together with an opaque `caseRef` and a short `reason`.
Keep notices, names and contact details outside the Hub. This bypasses quorum,
deletes the selected rows, votes and endorsements, and blocks submissions of
those exact intervals on the release even under another signing key. A full
mirror sync drops the removed rows. The private log records the decision and
case reference. Sign the log GET using `/api/v1/moderation/log` without its
query and the SHA-256 digest of an empty body.

### Paged dump

`GET /api/v1/dump` returns `{generatedAtUnix, count, limit, nextCursor,
segments[]}`. Segments of every status, hidden included, come in `id` order,
at most `limit` (1–1000, default 1000) per page. Pass `nextCursor` back as
`?cursor=` until it is empty. Pages use the immutable primary key, so a full
walk sees every segment that existed for the whole walk exactly once.
Use `publishedOnly=true` on each page to omit pending rows while retaining
hidden and approved rows.

### Errors

Except for per-item batch results, errors are JSON `{"error": "..."}`: 400 invalid input, 401 missing or bad
signature, 403 banned key or not a moderator, 404 unknown segment, 409 quorum
missing or moderator trust (configuration-managed), 413 body too large, 429 rate
limited (with `Retry-After`) or pending quota exhausted, 451 removed span, 503 replay cache full (retry), 507 database size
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
