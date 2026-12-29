---
title: Trade-offs
description: The honest tensions behind each architectural simplification, with the residual risk we choose to accept stated out loud.
sidebar:
  order: 4
---

> Backed by the six deep-dives under `knowledge-base/01-working/` (especially [jellyfin-integration-mechanics](/cleanyfin/research/jellyfin/), [federation-architecture](/cleanyfin/research/federation/), [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/), and [tech-stack-and-devops](/cleanyfin/research/tech-stack/)). See also [Architecture](/cleanyfin/design/architecture/), [Data Model](/cleanyfin/design/data-model/), [Decisions](/cleanyfin/project/decisions/), and [Open Questions](/cleanyfin/project/open-questions/).

Every design call below is a deliberate simplification (principle #3: simplify first). None of them are free; each carries a residual risk that we choose to accept and document plainly. Truly undecided calls live in [Open Questions](/cleanyfin/project/open-questions/) instead.

## The tensions

### 1. Skip vs. mute — native Jellyfin mute is still upstream-gated
- **Tension:** The signature "mute the profanity, keep the plot" experience ideally uses a native player mute action across every TV, phone, and browser client. Upstream Jellyfin Media Segments still supports only skip actions (feature request #3396 remains open).
- **Current call (R07):** Emit `skip` spans as native Jellyfin Media Segments (default `Commercial`, released in `v0.2.0`), add **live per-viewer profanity muting** on Jellyfin Web (`osd.js` + `/mutes`) and via the **experimental Google TV prototype** (`TvLiveMuteController` + `/tv-clock`, both merged on `main` and not yet tried end-to-end on a real screen), and offer on-demand `.edl` and `.mcf` exports for Kodi and MPlayer (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`). Never silently turn `mute` segments into skips.
- **Residual risk:** Clients outside Jellyfin Web, Kodi/MPlayer, and compatible Google TV audio setups (such as Apple TV, Roku, or fixed-volume HDMI-CEC passthrough receivers) cannot mute profanity live until upstream Jellyfin ships a native mute action.

### 2. Granularity vs. usability — 9 sliders vs. VidAngel's ~80 toggles
- **Tension:** VidAngel's ~80 per-title filters give surgical control but overwhelm setup. Too few axes prevent households from expressing what matters to them.
- **Current call (R05):** Fixed **9 categories × severity 0 to 3** plus free-form `tags` for the long tail. Granularity lives in the data (each segment is tagged individually), while default household profile setup stays simple at `/cleanyfin/profiles`.
- **Residual risk:** Some objections (such as blasphemy as a flag versus severity or specific themes) do not map cleanly onto 9 categories; optional boolean sub-tags remain an open question (Q6). Keeping a closed core enum is the trade that keeps federated data consistent.

### 3. Federation cost — mirrors, dumps, and signed Git bundles vs. S2S protocols
- **Tension:** ActivityPub, Nostr, Matrix, or shared-DB CRDTs carry heavy operational and moderation overhead for a small, append-mostly timestamp database.
- **Current call (R03, R09):** One self-hostable Hub with public paged `/dump` endpoints, turnkey self-syncing read-only mirrors (`docker-compose.mirror.yml`), multi-mirror read failover (up to 5 URLs), and deterministic Ed25519-signed Git curator bundles (`hubctl export-bundle` / `verify-bundle`).
- **Residual risk:** Live submissions still route to a primary Hub URL rather than peer-to-peer relays. Reads survive via mirrors and any operator can fork from public dumps or signed curator bundles with zero data loss.

### 4. Version matching — exact moviehash + local v1/v2 calibrations vs. automatic cut matching
- **Tension:** A timestamp is worthless against the wrong rip. Exact OpenSubtitles moviehash plus duration nails an identical file cheaply, while different encodes can shift by a constant offset or drift progressively (such as 23.976 fps vs. 25 fps PAL speedup).
- **Current call (R04):** Key segments to `(moviehash + durationMs)`, discover other rips privately via the full ETag-cached catalog (`GET /api/v1/catalog`), and bridge encodes locally via approved **v1 fixed-offset** or **v2 affine and piecewise calibrations** (including zero-second-SRT auto-align) with exact runtime checks and human review. Fail safe when no verified match exists.
- **Residual risk:** Coverage across distinct re-edited cuts (theatrical vs. extended vs. TV edit) still requires separate releases and human review rather than automatic cut guessing (Q7). Silently mis-timing a family filter is worse than leaving an unverified copy unmapped.

### 5. SQLite WAL (single writer + concurrent read pool) vs. Postgres scale
- **Tension:** Pure-Go SQLite in WAL mode gives zero-dependency setup (one static binary, no external database server), but writes serialize through one writer connection.
- **Current call:** Keep pure-Go SQLite WAL (`modernc.org/sqlite`) with a dedicated `query_only=on` read pool so reads and mirror syncs never stall each other, backed up safely with `hubctl backup` (and optional Litestream replication). Graduate to Postgres only if a public mega-hub approaches SponsorBlock write volumes.
- **Residual risk:** Very high concurrent write rates would eventually bottleneck a single writer, and operators must use `hubctl backup` rather than raw-copying an active WAL file.

### 6. Cooperative per-viewer filtering vs. server-side enforcement (R13)
- **Tension:** Jellyfin's native Media Segments pipeline is cooperative: the plugin now filters `GET /MediaSegments/{itemId}` per signed-in user (`MediaSegmentsActionFilter`), but a client still chooses whether to honor segments and original media routes remain reachable.
- **Current call (R13):** Ship dependable cooperative per-viewer filtering first across explicitly supported clients, document the trust boundary honestly, and keep server-side bypass-resistant enforcement on the longer-term roadmap gated by threat modeling, playback seam verification, and legal review.
- **Residual risk:** A determined user on an uncooperative client can bypass cooperative skips or live mutes. Cooperative filtering serves families who want filtering without claiming tamper-proof DRM-like enforcement.

### 7. Blur and crop deferred
- **Tension:** Visual blurring or cropping can soften nudity or gore without cutting a scene, but requires real-time video processing or transcoding that no native Jellyfin client segment API supports.
- **Current call (R05, R06):** Ship `skip`, `mute`, and `mark` while keeping `blur` and `crop` schema-reserved and out of scope for cooperative playback.
- **Residual risk:** Visual scenes must be skipped rather than masked.

### 8. Per-viewer profiles instead of routine per-movie unlock requests (R17)
- **Tension:** Earlier concepts included a viewer-initiated "ask for a bypass" workflow so a viewer could request temporary per-movie unlocks from a parent's phone.
- **Current call (R17):** Make per-viewer filter profiles (**Kids**, **Teens**, **Adults / Unfiltered**, and custom per-account rules at `/cleanyfin/profiles`) the primary household mechanism and deprioritize routine viewer-initiated unlock requests.
- **Residual risk:** Households that want an ad-hoc exception for one specific film adjust the profile or switch to an adult account rather than tapping a built-in unlock request button. That keeps everyday household setup simple and prevents unlocks from turning into a routine viewer habit.
