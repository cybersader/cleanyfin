---
title: Data Model — The Keystone
description: The 11-table Go Hub SQLite schema on main, 5-character k-anonymity lookups, v1/v2 calibrations, wire JSON, and export boundaries.
sidebar:
  order: 3
---

> Cleanyfin's data model is the translation layer that keeps timestamps portable across rips while storing rich filtering metadata outside Jellyfin's coarse native enum. Primitives are defined in [Concepts](/cleanyfin/design/concepts/); decisions live in [Decisions (R04–R09, R14–R18)](/cleanyfin/project/decisions/).

:::note[Jellyfin `MediaSegmentDto` boundary (R14)]
Jellyfin's shipped `MediaSegmentDto` carries only `Id`, `ItemId`, `Type`, `StartTicks`, and `EndTicks` (there is no `Action`, `StreamIndex`, or `Comment` field). Cleanyfin stores all rich metadata (category, severity, action, votes, verified tallies, curator endorsements, and calibration transforms) in its own Go Hub SQLite database and local household plugin stores. When emitting native skips to Jellyfin, the plugin maps eligible `skip` segments to the configured `MediaSegmentType` (default `Commercial`, configurable in plugin settings) and filters them per signed-in viewer via `MediaSegmentsActionFilter`. `mute` actions are never silently converted into skips; they are served separately on `/Cleanyfin/marking/items/{itemId}/mutes` for live Web and experimental TV muting, or exported to `.edl` / `.mcf`.
:::

## Canonical units and release keying (R04)

Times are stored **once, canonically, as integer milliseconds** relative to a release (`startMs`, `endMs`, `durationMs`), with checked bounds (`0 <= startMs < endMs <= durationMs`, maximum span 10 minutes and 20% of runtime). They are converted to Jellyfin ticks (`ms * 10000`) or EDL float seconds (`ms / 1000.0`) only at the export boundary.

Every release is identified by a **content fingerprint**, never by a local file path:

- **Primary fingerprint:** OpenSubtitles moviehash (`osh:<16 lowercase hex>`, computed from file size plus the first and last 64 KiB) paired with exact `durationMs`.
- **Fallback fingerprint:** `jf:<ItemId>` only when local file bytes cannot be read.
- **k-Anonymity lookups (R08):** Plugin lookups against `GET /api/v1/segments/hash/{prefix}`, `GET /api/v1/calibrations/hash/{prefix}`, and `GET /api/v1/calibrations/v2/hash/{prefix}` send only the first **5 hex characters** (`HashPrefixLength = 5`) of `SHA-256(fingerprint)` and filter exact matches locally.
- **Zero-query Private Movie Catalog:** Candidate discovery across different rips downloads the full public catalog from `GET /api/v1/catalog` (with `ETag` / `If-None-Match` caching and zero query parameters) and matches external movie IDs (`tmdb_movie` and `imdb`) and durations strictly locally inside Jellyfin.

## Cross-rip calibration (v1 fixed offset and v2 affine/piecewise)

```text
  Go Hub (release-relative ms)               Jellyfin Plugin (per local file)
  +------------------------------+           +------------------------------------------+
  | segment.startMs = 723000     |           | local file -> osh:<16 hex> + durationMs  |
  | keyed to target fingerprint  |--fetch--> | exact match? use directly                |
  +------------------------------+           | else opt-in v2 affine/piecewise or v1    |
                                             | offset calibration (exact runtime check) |
                                             +--------------------+---------------------+
                                                                  |
                                                                  v  per-viewer profile filter
                          Jellyfin skip ticks (ms * 10000) | Live /mutes (ms) | .edl / .mcf
```

- **v1 calibrations (`calibration`):** Store an approved fixed millisecond offset (`offsetMs`) between `source_fingerprint` and `target_fingerprint`, verified against both durations and anchor count.
- **v2 calibrations (`calibration_v2`):** Support both **affine** mappings (constant shift plus frame-rate drift such as 23.976 fps vs. 25 fps PAL speedup) and **piecewise** mappings (multiple verified anchor points across a film), generated locally via two-subtitle comparison or zero-second-SRT auto-align against a Private Movie Catalog candidate.
- **Fail-safe policy:** Uncertain or unapproved calibrations are never applied silently. If no exact match or verified approved calibration exists, Cleanyfin returns no community segments for that copy rather than guessing.

## Go Hub SQLite schema (`main`)

The Go Hub (`server/internal/store`) runs pure-Go SQLite (`modernc.org/sqlite`) in WAL mode with one serialized writer and a concurrent `query_only=on` read pool across **11 tables**:

| Table | Purpose |
| --- | --- |
| `segment` | Crowdsourced spans keyed by `fingerprint` (`id`, `fingerprint`, `duration_ms`, `start_ms`, `end_ms`, `category`, `severity`, `action`, `submitter_id`, `votes`, `status`, `created_at`). New rows land `pending` and are never served publicly by default until a moderator sets `approved`. |
| `vote` | One signed vote (`+1` or `-1`) per `(segment_id, submitter_id)`. Votes are informational and count toward verified-voter takedown quorum (`CLEANYFIN_HIDE_QUORUM`); naive score thresholds never auto-hide segments. |
| `submitter` | Signing key trust levels (`ed25519:<32 hex>` -> `banned`, `new`, `verified`, or `moderator` synced from `CLEANYFIN_MODERATOR_KEYS`). |
| `moderation_log` | Append-only audit log of every segment, calibration, release, title, trust, and takedown action (`GET /api/v1/moderation/log`). |
| `calibration` | Version 1 fixed-offset release calibrations (`source_fingerprint`, `target_fingerprint`, `offset_ms`, durations, anchor count, approval status). |
| `calibration_v2` | Version 2 affine and piecewise release calibrations with model parameters, verified anchors, exact duration metadata, and moderator approval status. |
| `release_title` | Opt-in signed external ID links (`scheme` in `tmdb_movie`, `imdb`, or `wikidata`, `external_id`, and `duration_ms`; no title text or release year) linked to release fingerprints to power the ETag-cached Private Movie Catalog (`GET /api/v1/catalog`). |
| `curator_profile` | Verified curator handles, display names, bios, and signing key bindings (`GET /api/v1/curators`). |
| `curator_endorsement` | Per-curator endorsements and lock flags on approved segments (`R09`). |
| `takedown` | Permanent DMCA and emergency takedown records (`POST /api/v1/takedowns`) that permanently delete targeted segments (along with their votes, endorsements, and orphaned v2 calibrations or release titles) and reject re-submissions with HTTP `451`. |
| `mirror_meta` | Read-only mirror sync metadata and safety markers preventing a mirror sync from overwriting a writable Hub database. |

All Hub writes require Ed25519 request signatures (`cleanyfin-request-v1`). Households also maintain their own private local JSONL marking store (`cleanyfin-marking-v1/`), edition verification cache (`cleanyfin-editions-v1/`), and per-viewer profile store (`/cleanyfin/profiles`) inside Jellyfin's plugin configuration folder, none of which are ever uploaded to a Hub.

## Wire JSON (`Segment`)

Every `Segment` returned by `/api/v1/segments`, `/api/v1/segments/hash/{prefix}`, and `/api/v1/dump` carries these exact JSON fields (`server/internal/store/store.go`):

```json
{
  "id": "019f2c1a7e4b3d4e218c6a0d5f1234ab",
  "fingerprint": "osh:8e245d9679d31e12",
  "durationMs": 7412000,
  "startMs": 723000,
  "endMs": 729500,
  "category": "profanity",
  "severity": 2,
  "action": "mute",
  "submitterId": "ed25519:3af91c04e8b2d176a5c90f1248de6b31",
  "votes": 6,
  "verifiedUpvotes": 4,
  "verifiedDownvotes": 0,
  "status": "approved",
  "createdAt": 1766520000,
  "endorsedBy": ["family-safe"],
  "endorsedByIds": ["ed25519:9c41b280e1d5f7234a6890bcdef12345"],
  "curatorLocked": true
}
```

- `durationMs`, `startMs`, and `endMs` are integer milliseconds; `createdAt` is Unix seconds.
- `endorsedBy`, `endorsedByIds`, and `curatorLocked` are populated when a lookup supplies `?curators=...` (`R09`).
- `status` is `pending`, `approved`, or `hidden`. Default reads serve `approved` segments only; `pending` rows are never served unless explicitly requested for review (`includePending=true`), and `hidden` rows are never served for playback.

## Export and playback translation boundaries

Translation happens strictly at the playback or export boundary, never by mutating canonical milliseconds:

| Target | Time unit | Action and filtering behavior |
| --- | --- | --- |
| **Jellyfin native Media Segments (`IMediaSegmentProvider` + `MediaSegmentsActionFilter`)** | Ticks (`ms * 10000`), bounded to `[0, runtime]` | Emits eligible `skip` segments as the configured `MediaSegmentType` (default `Commercial`). `MediaSegmentsActionFilter` filters Cleanyfin segments per signed-in viewer profile (`Cache-Control: private, no-store`) without touching other providers. `mute` and `mark` segments are never emitted as skips. |
| **Live Web & Google TV muting (`GET /Cleanyfin/marking/items/{itemId}/mutes`)** | Integer milliseconds | Returns the signed-in viewer's eligible `mute` spans (`profanity`, `sexual_dialogue`, `crude`, or profile overrides) for live audio muting in Jellyfin Web (`osd.js`) and the experimental Google TV `TvLiveMuteController`. |
| **MovieContentFilter `.mcf` (1.1.0)** | WebVTT timestamps (`HH:MM:SS.mmm`) | Full category, severity, and `skip`/`mute` action metadata exported from `/cleanyfin/tools` and the Hub Web UI. |
| **Kodi / MPlayer `.edl`** | Float seconds (`ms / 1000.0`) | Action `0` (cut/skip) for `skip` segments and action `1` (mute) for `mute` segments; exported on demand without requiring a writable library mount (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`). |

## Early normalized SQL design sketch (historical reference)

The SQL below is the **early July 2026 normalized design sketch** preserved for conceptual reference. It is **not** the live Go Hub schema (which uses the 11-table fingerprint-keyed SQLite schema documented above) and is not a planned migration:

```sql
-- Historical design sketch only (not the live 11-table Hub schema above).
CREATE TABLE title (
  id INTEGER PRIMARY KEY, tmdb_id TEXT, imdb_id TEXT, name TEXT NOT NULL, year INTEGER
);
CREATE TABLE release (
  id INTEGER PRIMARY KEY, title_id INTEGER NOT NULL REFERENCES title(id),
  moviehash TEXT, runtime_ms INTEGER NOT NULL, cut_label TEXT
);
CREATE TABLE segment (
  uuid TEXT PRIMARY KEY, release_id INTEGER NOT NULL REFERENCES release(id),
  start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL,
  category TEXT NOT NULL, severity INTEGER NOT NULL, action TEXT NOT NULL
);
```

## Honest limitations

- **Moviehash is a fast identity hash, not a perceptual fingerprint:** Re-muxing a file changes its OpenSubtitles moviehash. Private Movie Catalog discovery plus v1/v2 local calibration bridges different encodes, while still requiring human review and exact duration verification.
- **Distinct cuts need distinct releases:** Theatrical, extended, and TV edits genuinely have different timelines; automatic cut equivalence without human confirmation remains intentionally unbuilt (Q7).
- **Exact shelf delivery uses full SHA-256 edition binding:** While cooperative playback uses fast moviehash keys, the longer-term exact playback-shelf track binds each local file to a full-file SHA-256 and `ffprobe` stream layout digest (`cleanyfin-editions-v1/`).

See [Open Questions](/cleanyfin/project/open-questions/) for ongoing modeling questions (such as Q6 sub-tags and Q7 cross-cut verification) and [Contribution Workflows](/cleanyfin/design/contribution-workflows/) for how records are created, moderated, and mirrored.
