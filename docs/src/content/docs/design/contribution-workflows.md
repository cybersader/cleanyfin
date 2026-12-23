---
title: Contribution Workflows
description: How a mark goes from a couch button press to a reviewed household skip, a signed Hub contribution, a curator endorsement, and a mirrored dataset.
sidebar:
  order: 4
---

> Backed by [federation architecture](/cleanyfin/research/federation/) and [taxonomy and data model](/cleanyfin/research/taxonomy/). See also [Data Model](/cleanyfin/design/data-model/), [Architecture](/cleanyfin/design/architecture/), and [On-TV Quick-Mark](/cleanyfin/design/tv-quick-mark/).

Cleanyfin separates fast, zero-friction **capturing** while watching from deliberate **reviewing**, **moderation**, and **curation** afterward. That keeps movie night uninterrupted while protecting households from unvetted or vandalized filters.

## 1. Capturing while watching

Four marking surfaces feed the same household capture store on your Jellyfin server:

- **Jellyfin Web OSD:** Click the Cleanyfin control in the video player bar, press `Shift+M` for an instant timestamp mark, or press `Shift+S` to start and close a scene span.
- **Phone shortcut (`/cleanyfin`):** Open `/cleanyfin` from your phone home screen (QR code in Jellyfin plugin settings) to tap **Mark**, pick a rough category, or start/stop a span against whatever is playing in the household.
- **Google TV / Android TV Quick-Mark:** Press your configured spare remote button to open the on-screen Quick-Mark drawer (capture, start/end scene span, or scan an offline QR code to jump into your phone) or fire a silent instant mark that can arm a 3-minute phone handoff banner.
- **Standalone PWA (`pwa/`):** Optional browser app for marking directly against Jellyfin `/Sessions` and submitting to a Hub.

All timestamps are stored as **integer milliseconds relative to the release**, and no audio, video, screenshot, or subtitle text is ever transmitted to a Hub (R01).

## 2. Reviewing, cross-rip calibration, and Hub voting (`/cleanyfin/review`)

After the movie (or via the 3-minute phone handoff), a household reviewer opens `/cleanyfin/review`:

1. **Refine and publish locally:** Trim exact start and end timestamps, pick the category (`profanity`, `sexual_dialogue`, `sex_scene`, `nudity`, `violence`, `gore`, `disturbing`, `substance_use`, `crude`), severity (`0` to `3`), and action (`skip`, `mute`, or `mark`), then approve for native Jellyfin playback.
2. **Inspect and vote on Hub segments:** When a Hub is configured, Review fetches matching community segments using k-anonymity hash-prefix queries so reviewers can compare them against local marks and cast signed **upvote (`+1`)** or **downvote (`-1`)** signals (`POST /Cleanyfin/marking/hub-vote`) using their per-user Ed25519 key.
3. **Share accepted marks to the Hub:** Reviewers can publish accepted household marks to the primary Hub (`POST /Cleanyfin/marking/items/{itemId}/share-hub`), with duplicate detection and per-user Ed25519 signing (`cleanyfin-request-v1`).
4. **Compare subtitles for cross-rip calibration (R04):** If your copy is a different rip from a release that already has Hub segments, you can select or upload a reference `.srt`/`.vtt` file in `/cleanyfin/review`. `SubtitleAlignment.cs` compares normalized cue timing strictly inside your Jellyfin server, displays the computed millisecond offset and anchor count, and lets you publish a signed metadata-only calibration (`sourceFingerprint`, `targetFingerprint`, `offsetMs`, durations, and anchor count) to `POST /api/v1/calibrations`.
5. **Export portable files:** Download **MovieContentFilter `.mcf` (1.1.0)** or **Kodi/mpv `.edl`** files directly from Review or from the Hub's embedded Web UI.

## 3. Hub moderation and embedded Web UI (`/`)

Every Go Hub serves a zero-external-dependency Web UI at `/` with four tabs (**Overview**, **Lookup & Export**, **Curators**, and **Sign & Moderate**):

| Mechanism | Shipped rule | Why |
| --- | --- | --- |
| **Per-key Ed25519 identity** | Writes are signed with `cleanyfin-request-v1` (method, path, timestamp, nonce, body SHA-256). No email or password account is required. | Prevents spoofing and replay without collecting PII. |
| **Browser WebCrypto signing** | The Hub Web UI signs requests locally in browser memory using the WebCrypto Ed25519 API. Private keys are never transmitted to the server. | Safe moderation and curator management from any browser without installing CLI tools. |
| **Moderator approval** | New submissions start `pending` and are never served by default until a configured moderator (`CLEANYFIN_MODERATOR_KEYS`) marks them `approved`. | Stops unvetted or hostile skips from reaching households. |
| **Verified-voter takedown quorum** | Taking down an `approved` segment (`approved -> hidden`) requires at least `CLEANYFIN_HIDE_QUORUM` verified/moderator downvotes and more verified downvotes than upvotes. | Prevents unilateral takedowns while keeping vandalism easy to reverse. |
| **Rate limits and size caps** | Per-IP and per-key write rate limits, span caps (at most 10 minutes and 20% of runtime), and optional SQLite `CLEANYFIN_MAX_DB_BYTES` guard. | Protects self-hosted Hubs on modest hardware. |

## 4. Curators, self-syncing mirrors, and signed Git bundles (R09)

- **Curator Directory:** Verified contributors and moderators can publish a handle, display name, and bio on the Hub, then endorse or lock approved segments. Households copy handles from the Hub's **Curators** tab into Jellyfin's `SubscribedCurators` setting (and can optionally enable `CuratorsOnly`).
- **Zero-trust precedence:** The Jellyfin plugin enforces precedence locally in this order: **household marks > subscribed curator locked segments > subscribed curator endorsed segments > general approved community segments**, scoped per category so an excluded category can never suppress an allowed one.
- **Self-syncing read-only mirrors:** Anyone can mirror a Hub using `docker-compose.mirror.yml` (`CLEANYFIN_READ_ONLY=true` and `CLEANYFIN_MIRROR_SOURCE=<upstream>`). Mirrors sync segments, calibrations, curator profiles, and endorsements atomically on a 15-minute schedule and refuse to overwrite a writable Hub database.
- **Signed Git curator bundles (`cleanyfin-curator-bundle-v1`):** Curators can export their endorsed segments and calibrations into a deterministic, timestamp-free, Ed25519-signed JSON file suitable for Git hosting:

```bash
hubctl export-bundle -db /data/cleanyfin.db -curator family-safe -key curator.pem -out family-safe.bundle.json
hubctl verify-bundle -in family-safe.bundle.json
```

Verification enforces exact canonical JSON bytes, sorted order, keyId-to-publicKey binding, SHA-256 payload digest, and Ed25519 signature checks before trusting any bundle.

## 5. Automation gate (R10)

Automated subtitle word-list scans stay strictly **suggestion-only**: scanned matches enter a household's review queue and never become active Jellyfin skips or Hub submissions until a human reviewer explicitly confirms and approves them.
