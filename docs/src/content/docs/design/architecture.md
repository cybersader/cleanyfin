---
title: Architecture
description: How cleanyfin's four stacks fit together across the Jellyfin plugin, Go Hub, self-syncing mirrors, and couch marking surfaces.
sidebar:
  order: 2
---

> Backed by [Jellyfin integration mechanics](/cleanyfin/research/jellyfin/), [tech stack and DevOps](/cleanyfin/research/tech-stack/), and [federation architecture](/cleanyfin/research/federation/). Cooperative client filtering is the first-release target (R13), while server-side enforcement remains on the longer-term [Roadmap](/cleanyfin/project/roadmap/).

## Overview

**The Hub and its open CC0 dataset are the shared core; the Jellyfin plugin, Web UI, and TV companion are thin, zero-trust clients around it.** Everything crossing the Hub network is metadata only: release fingerprints, integer millisecond spans, categories, edit actions, release calibrations, optional external movie ID links, and Ed25519 signatures. Hubs never receive audio, video, screenshots, or subtitle text (R01). Inside the household server, local review allows a bounded 15-second unstored FFmpeg audio preview (`Cache-Control: no-store`, zero files written to disk, R16) and local camera-cut decoding for the [edge finder](/cleanyfin/design/edge-finder/) (R20). Sending up to 24 small scene stills to an outside OpenAI-compatible vision model is blocked by default (**Never**) and happens only if an administrator chooses **Ask each time** or **Always** under R20.

```text
  Marking & Playback Surfaces                        Jellyfin Server (10.11 / 12.4)
  +-----------------------------------------+        +--------------------------------------------+
  | Jellyfin Web OSD                        |------->| Cleanyfin C# Plugin                        |
  |  - Mark (Shift+M / Shift+S)             |        |  - Mark, Review, Profiles & Tools pages    |
  |  - Live per-viewer muting (/mutes)      |        |    (/cleanyfin, /review, /profiles, /tools)|
  | Built-in Phone Capture (/cleanyfin)     |        |  - MediaSegmentsActionFilter (per-viewer)  |
  | Built-in Review page (/review) & /tools |        |  - Local subtitle align & zero-2nd-SRT v2  |
  |  - Provisional 15s local preview (R16)  |        |  - TvPlaybackClock (/tv-clock)             |
  | Google TV Quick-Mark APK (remote +      |        |  - Per-user Ed25519 Hub writes/votes       |
  |  experimental live TV muting)           |        |  - IMediaSegmentProvider (native skip)     |
  | Standalone Marking PWA (pwa/)           |        |  - Multi-mirror failover (up to 5 URLs)    |
  +-----------------------------------------+        +---------------------+----------------------+
                                                                           |
                      GET /api/v1/segments/hash/{prefix} (5-char k-anon)   |  POST /api/v1/segments(/batch)
                      GET /api/v1/calibrations[/v2]/hash/{prefix} (opt-in) |  POST /api/v1/segments/{id}/vote
                      GET /api/v1/catalog (full ETag-cached local match)   |  POST /api/v1/calibrations[/v2]
                                                                           |  POST /api/v1/releases/title
                                                                           v
                                                     +--------------------------------------------+
  Federation & Offline Mirrors                       | Cleanyfin Go Hub (cleanyfin-api)           |
  +-----------------------------------------+        |  - SQLite WAL (1 writer + read pool)       |
  | Self-Syncing Read-Only Mirrors          |<-dumps-|  - 11 SQLite tables + hubctl backup        |
  | (docker-compose.mirror.yml)             |        |  - Embedded Web UI & Curator Directory     |
  | Signed Git Curator Bundles (hubctl)     |        |  - Browser WebCrypto Ed25519 console       |
  +-----------------------------------------+        |  - Wave A moderation, takedowns & log      |
                                                     +--------------------------------------------+
```

## The two loops

### Read (filter and live-mute) loop

1. **Fingerprint resolution:** `CleanyfinSegmentProvider` (`IMediaSegmentProvider`) resolves each local media file to an OpenSubtitles moviehash (`osh:<16 hex>`, with `jf:<ItemId>` fallback when file bytes are unavailable, R04).
2. **Household marks first:** Published household marks authored and approved inside `/cleanyfin/review` always take precedence over community data.
3. **k-Anonymity Hub lookup with multi-mirror failover:** When one or more Hub or mirror URLs are configured in `ApiBaseUrl` (up to five comma-separated or newline-separated URLs), the provider queries `GET /api/v1/segments/hash/{prefix}` using the first 5 hex characters of `SHA-256(fingerprint)` (`HashPrefixLength = 5`) and filters exact fingerprint matches locally (R08). If the primary Hub fails with a network error, timeout, or 5xx response, the provider fails over to the next configured mirror while strictly refusing failover on 4xx client errors.
4. **Opt-in R04 cross-rip calibration fallback (v1 and v2):** When `UseCalibratedHubSegments` is enabled and no exact fingerprint match exists, the provider queries k-anonymous v2 affine/piecewise calibrations (`GET /api/v1/calibrations/v2/hash/{prefix}`) and v1 fixed-offset calibrations (`GET /api/v1/calibrations/hash/{prefix}`), verifies an unambiguous approved mapping against the local file's exact runtime, fetches the target release's segments, and transforms timestamps locally.
5. **Private Movie Catalog discovery:** In `/cleanyfin/tools`, the plugin can download the Hub's full public catalog (`GET /api/v1/catalog`, taking zero query parameters and revalidated with `ETag` / `If-None-Match`) and match external movie IDs (`tmdb_movie` and `imdb`) and durations strictly locally inside Jellyfin, so the Hub never learns which movies a household owns.
6. **R09 curator precedence:** When `SubscribedCurators` is configured, the provider verifies `EndorsedBy` and `EndorsedByIDs` locally against the subscribed list, drops unendorsed segments when `CuratorsOnly` is enabled, and applies same-category precedence: household marks first, then subscribed curator locked segments, then subscribed curator endorsed segments, then general approved community segments.
7. **Native segment emission and per-viewer profile filtering:** Eligible `skip` actions (bounded to `[0, runtime]`, at most 10 minutes and 20% of runtime, filtered by `SegmentCategories`) are emitted as the configured Jellyfin `MediaSegmentType` (default `Commercial`, which Wholphin and Jellyfin Web can auto-skip). On `GET /MediaSegments/{itemId}`, `MediaSegmentsActionFilter` hooks Jellyfin's `MediaSegmentsController.GetItemSegments`, resolves the signed-in user's profile from `/cleanyfin/profiles` (with optional Jellyfin parental-rating fallback), keeps only Cleanyfin segments matching that viewer's category and severity thresholds while leaving segments from other providers (such as Intro Skipper) untouched, and sets `Cache-Control: private, no-store`. `mute` and `mark` actions are never silently emitted as skips.
8. **Live per-viewer profanity muting:** Eligible `mute` spans for the signed-in viewer's profile are served on `GET /Cleanyfin/marking/items/{itemId}/mutes`. Jellyfin Web's in-memory `osd.js` mutes and unmutes the HTML5 `<video>` element live during playback, and the experimental Google TV `TvLiveMuteController` pairs `/mutes` with millisecond playback anchors from `GET /Cleanyfin/marking/tv-clock` (`TvPlaybackClock`).

### Write (mark, review, calibrate, and share) loop

1. **In-session capture:** Viewers stamp rough moments from Jellyfin Web's in-player OSD (`Shift+M` / `Shift+S`, injected in memory by `WebOsdPipeline.cs` with zero disk edits), the phone shortcut at `/cleanyfin`, or the **Cleanyfin Quick-Mark** Google TV companion app (which calls `POST /Cleanyfin/marking/quick-capture` and can arm a 3-minute per-user phone handoff banner).
2. **Local review, audio preview, and cross-copy alignment:** Reviewers open `/cleanyfin/review` to trim start and end, approve, and turn scenes on. In `/cleanyfin/tools` they run suggestion-only subtitle word-list scans (with SDH and homograph guardrails), verify tricky cues with the provisional 15-second unstored local audio preview (`R16`), inspect and vote on overlapping Hub segments, and align different rips locally using either a reference `.srt`/`.vtt` file or zero-second-SRT auto-align against a Private Movie Catalog candidate to produce v1 offset or v2 affine/piecewise calibrations without sending subtitle text over the wire.
3. **Rights-safe signed Hub writes:** Sharing to a Hub requires explicit CC0-1.0 confirmation and automatically blocks `external-import` marks so third-party licensed files never enter the CC0 corpus. Accepted household marks submit in signed chunks of up to 100 via `POST /api/v1/segments/batch` (falling back to sequential `POST /api/v1/segments` on older Hubs). Every Hub write (segment, batch, vote, calibration, or opt-in title link) is signed inside Jellyfin using that signed-in user's own derived Ed25519 key (`cleanyfin-request-v1`) and sent strictly to the primary Hub URL (`PluginConfiguration.PrimaryUrl`), never to a read-only mirror. API keys are always refused (`403 NotAPerson`).

## Component boundaries

| Component | Stack | Role |
| --- | --- | --- |
| **Go Hub (`server/`)** | Go, pure-Go `modernc.org/sqlite` (WAL), `go:embed` | 11-table SQLite store for segments, votes, submitters, moderation log, v1/v2 calibrations, release titles, curators, endorsements, permanent takedowns, and mirror metadata; 5-char k-anonymity lookups; ETag-cached `GET /api/v1/catalog`; Wave A moderation (`CLEANYFIN_SUBMISSION_POLICY=verified`, batch submit, release moderation, DMCA takedowns); embedded 3-tab Web UI at `/` with WebCrypto Ed25519 signing; self-syncing read-only mirrors (`CLEANYFIN_MIRROR_SOURCE`); `hubctl` CLI for online SQLite WAL backups (`hubctl backup`) and signed Git curator bundles (`cleanyfin-curator-bundle-v1`). |
| **Jellyfin Plugin (`plugin/`, `delivery/`)** | C# on .NET 9 (Jellyfin `10.11`) and .NET 10 (Jellyfin `12.4`) | `IMediaSegmentProvider`, `MediaSegmentsActionFilter` per-viewer filtering, `/cleanyfin`, `/cleanyfin/review`, `/cleanyfin/profiles`, and `/cleanyfin/tools` pages, multi-mirror failover, v1/v2 calibration fallback, Private Movie Catalog local matcher, `WebOsdPipeline` + `osd.js` live Web muting and OSD marking, `TvPlaybackClock` (`/tv-clock`), local subtitle scan and alignment, provisional 15-second local audio preview (`R16`), per-user Ed25519 Hub signing, `.mcf` 1.1.0 and Kodi `.edl` exporters. |
| **Google TV Companion (`tv-companion/`)** | Kotlin, Android TV Leanback, Android Keystore | Quick Connect sign-in, minimal `AccessibilityService` (`canRetrieveWindowContent="false"`) spare-button listener, focusable Quick-Mark drawer with offline ISO/IEC 18004 QR code, Silent Instant Mark mode, and experimental `TvLiveMuteController` (`AudioManager` + `/tv-clock` + a 2-second mute test). Never forks Wholphin or Jellyfin TV. |
| **Standalone PWA (`pwa/`)** | Vite + TypeScript | Optional standalone marking client for talking directly to Jellyfin `/Sessions` and the Hub API. |

## Concurrency, mirrors, and backups

- **SQLite WAL read pool:** `server/internal/store` serializes writes on a single writer connection while serving reads through a dedicated `query_only=on` connection pool, so live Hub and mirror read endpoints never stall behind a 15-minute atomic mirror sync transaction.
- **Non-blocking mirror startup:** Self-syncing mirrors verify the target DB is not an active writable Hub (`ErrNotAMirrorDB`) synchronously on startup, then bind HTTP immediately so `/healthz` and cached local data stay online even if upstream is temporarily unreachable. Mirrors sync segments, v1 calibrations, v2 calibrations, release titles, curator profiles, and curator endorsements atomically.
- **Backups vs. public dumps:** Public `/dump` endpoints replicate published metadata for mirrors and auditors, whereas disaster recovery for a writable Hub must use **`hubctl backup`** (SQLite `VACUUM INTO`, verified with `PRAGMA integrity_check`) so the database and WAL state are captured consistently. **Never copy a raw SQLite `.db` file while `cleanyfin-api` is running**, because copying an active WAL database can silently produce a corrupt or incomplete backup.

## Current honest limits

- **Cooperative client filtering vs. server-side enforcement (R13):** Native Jellyfin Media Segments skips and live Web/TV profanity muting are cooperative and best-effort (players decide whether to honor segments, and original media remains reachable to uncooperative clients). Server-side per-profile bypass-resistant enforcement remains on the longer-term [Roadmap](/cleanyfin/project/roadmap/).
- **Native upstream mute still open:** Jellyfin has not yet shipped a native Media Segments mute action (upstream request #3396). Cleanyfin covers profanity muting via live per-viewer Jellyfin Web muting (`osd.js`) and the experimental Google TV companion muting prototype (`TvLiveMuteController`, subject to TV/AVR fixed-volume and HDMI-CEC passthrough limits), both merged on `main` (unreleased and not yet tried end-to-end on a real screen), plus portable Kodi/MPlayer `.edl` or `.mcf` exports (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`).
- **No visual masking:** Blur or crop masking has no native Jellyfin player primitive and remains out of scope for cooperative playback.
