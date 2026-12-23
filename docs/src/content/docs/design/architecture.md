---
title: Architecture
description: How cleanyfin's four stacks fit together across the Jellyfin plugin, Go Hub, self-syncing mirrors, and couch marking surfaces.
sidebar:
  order: 2
---

> Backed by [Jellyfin integration mechanics](/cleanyfin/research/jellyfin/), [tech stack and DevOps](/cleanyfin/research/tech-stack/), and [federation architecture](/cleanyfin/research/federation/). Cooperative client filtering is the first-release target, while server-side enforcement remains on the longer-term [Roadmap](/cleanyfin/project/roadmap/).

## Overview

**The Hub and its open CC0 dataset are the shared core; the Jellyfin plugin, Web UI, and TV companion are thin, zero-trust clients around it.** Everything crossing the network is metadata only: release fingerprints, integer millisecond spans, categories, edit actions, release offsets, and Ed25519 signatures. No audio, video, screenshots, or subtitle text ever leaves your Jellyfin server (R01).

```text
  Marking Surfaces                                   Jellyfin Server (10.11 / 12.4)
  +-------------------------------------+            +----------------------------------------+
  | Jellyfin Web OSD (Shift+M / Shift+S)|----------->| Cleanyfin C# Plugin                    |
  | Built-in Phone Capture (/cleanyfin) |            |  - Capture & Review UI (/cleanyfin/*)  |
  | Built-in Review Editor (/review)    |            |  - Local subtitle-cue alignment (R04)  |
  | Google TV Quick-Mark APK (remote)   |            |  - Per-user Ed25519 Hub writes/votes   |
  | Standalone Marking PWA (pwa/)       |            |  - IMediaSegmentProvider (native skip) |
  +-------------------------------------+            |  - Multi-mirror failover (up to 5 URLs)|
                                                     +-------------------+--------------------+
                                                                         |
                          GET /api/v1/segments/hash/{prefix} (k-anon)    |   POST /api/v1/segments
                          GET /api/v1/calibrations/hash/{prefix} (opt-in)|   POST /api/v1/segments/{id}/vote
                                                                         |   POST /api/v1/calibrations
                                                                         v
                                                     +----------------------------------------+
  Federation & Offline Mirrors                       | Cleanyfin Go Hub (cleanyfin-api)       |
  +-------------------------------------+            |  - SQLite WAL (1 writer + read pool)   |
  | Self-Syncing Read-Only Mirrors      |<-- /dump --|  - Embedded Web UI & Curator Directory |
  | (docker-compose.mirror.yml)         |            |  - Browser WebCrypto Ed25519 console   |
  | Signed Git Curator Bundles (hubctl) |            |  - .mcf (1.1.0) & Kodi .edl exports    |
  +-------------------------------------+            +----------------------------------------+
```

## The two loops

### Read (filter) loop

1. **Fingerprint resolution:** `CleanyfinSegmentProvider` (`IMediaSegmentProvider`) resolves the local media file to an OpenSubtitles moviehash (`osh:<16 hex>`, with `jf:<ItemId>` fallback when a file is unavailable, R04).
2. **Household marks first:** Published household marks authored and approved inside `/cleanyfin/review` always take precedence.
3. **k-Anonymity Hub lookup with multi-mirror failover:** When one or more Hub/mirror URLs are configured in `ApiBaseUrl` (up to five comma-separated or newline-separated URLs), the provider queries `GET /api/v1/segments/hash/{prefix}` using a short SHA-256 prefix of the fingerprint and filters exact fingerprint matches locally (R08). If the primary Hub fails with a network error, timeout, or 5xx response, the provider fails over to the next configured mirror while strictly refusing failover on 4xx client errors.
4. **Opt-in R04 cross-rip calibration fallback:** When `UseCalibratedHubSegments` is enabled and no exact fingerprint match exists, the provider queries `GET /api/v1/calibrations/hash/{prefix}` (also k-anonymous), verifies an unambiguous approved offset against the local file's runtime, fetches the target release's segments, and shifts them locally.
5. **R09 curator precedence:** When `SubscribedCurators` is configured, the provider verifies `EndorsedBy` and `EndorsedByIDs` locally against the subscribed list, drops unendorsed segments if `CuratorsOnly` is enabled, and applies same-category precedence: household marks first, then subscribed curator locked segments, then subscribed curator endorsed segments, then general approved community segments.
6. **Native segment emission:** Eligible `skip` actions (bounded to `[0, runtime]`, at most 10 minutes and 20% of runtime, filtered by `SegmentCategories`) are emitted as the configured Jellyfin `MediaSegmentType` (default `Commercial`, which Wholphin and Jellyfin Web can auto-skip). `mute` and `mark` actions are never emitted as skips.

### Write (mark, review, calibrate, and share) loop

1. **In-session capture:** Viewers stamp rough moments from Jellyfin Web's in-player OSD (`Shift+M` / `Shift+S`, injected in memory by `WebOsdPipeline.cs` with zero disk edits), the phone shortcut at `/cleanyfin`, or the **Cleanyfin Quick-Mark** Google TV companion app (which calls `POST /Cleanyfin/marking/quick-capture` and can arm a 3-minute per-user phone handoff banner).
2. **Local review and alignment:** Reviewers open `/cleanyfin/review` to trim exact start/end bounds, inspect overlapping Hub community segments, upvote or downvote Hub segments, and optionally run local subtitle-cue comparison (`SubtitleAlignment.cs`) against another rip's `.srt`/`.vtt` file to measure a millisecond offset without sending subtitle text over the wire.
3. **Signed Hub writes:** Every Hub write (segment submission, vote, or calibration) is signed inside the Jellyfin server using that signed-in Jellyfin user's own derived Ed25519 key (`cleanyfin-request-v1`) and sent strictly to the primary Hub URL (`PluginConfiguration.PrimaryUrl`), never to a read-only fallback mirror. API keys are always refused (`403 NotAPerson`).

## Component boundaries

| Component | Stack | Role |
| --- | --- | --- |
| **Go Hub (`server/`)** | Go 1.27, pure-Go `modernc.org/sqlite` (WAL), `go:embed` | Crowdsourced segment, vote, calibration, and curator store; k-anonymity lookups; embedded Web UI at `/` with WebCrypto Ed25519 signing; paged `/dump` endpoints; self-syncing read-only mirror runner (`CLEANYFIN_MIRROR_SOURCE`); `hubctl` CLI for signed Git curator bundles (`cleanyfin-curator-bundle-v1`). |
| **Jellyfin Plugin (`plugin/`, `delivery/`)** | C# on .NET 9 (Jellyfin `10.11`) and .NET 10 (Jellyfin `12.4`) | `IMediaSegmentProvider`, multi-mirror failover, household capture/review HTTP routes and UI, in-player Web OSD filter, local subtitle alignment, per-user Ed25519 Hub signing, `.mcf` 1.1.0 and Kodi `.edl` exporters. |
| **Google TV Companion (`tv-companion/`)** | Kotlin, Android TV Leanback, Android Keystore | Quick Connect sign-in, minimal `AccessibilityService` spare-button listener, focusable Quick-Mark drawer with offline ISO/IEC 18004 QR code, and Silent Instant Mark mode. Never forks Wholphin or Jellyfin TV. |
| **Standalone PWA (`pwa/`)** | Vite + TypeScript | Optional standalone marking client for talking directly to Jellyfin `/Sessions` and the Hub API. |

## Concurrency, mirrors, and backups

- **SQLite WAL read pool:** `server/internal/store` serializes writes on a single writer connection while serving reads through a dedicated `query_only=on` connection pool, so live Hub and mirror read endpoints never stall behind a 15-minute atomic mirror sync transaction.
- **Non-blocking mirror startup:** Self-syncing mirrors verify the target DB is not an active writable Hub (`ErrNotAMirrorDB`) synchronously on startup, then bind HTTP immediately so `/healthz` and cached local data stay online even if upstream is temporarily unreachable.
- **Backups vs. public dumps:** Public `/dump` endpoints replicate published metadata for mirrors and auditors, whereas disaster recovery for a writable Hub requires copying the SQLite database file (preserving WAL state) or taking an online SQLite backup.

## Current honest limits

- **Cooperative client skips vs. enforcement:** Jellyfin Media Segments are global per item and acted on cooperatively by players (polling roughly every 500 ms in Wholphin). Server-side per-profile bypass-resistant enforcement remains a separate longer-term track on the [Roadmap](/cleanyfin/project/roadmap/).
- **No native Jellyfin mute action:** Native Media Segments only skip (dropping both audio and video for the span). True audio-only mute uses exported Kodi/mpv `.edl` files or `.mcf` 1.1.0 exports.
- **No visual masking:** Blur or crop masking has no native Jellyfin player primitive and remains out of scope for cooperative playback.
