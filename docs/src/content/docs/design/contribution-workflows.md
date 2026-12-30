---
title: Contribution Workflows
description: How a mark goes from a couch button press to a reviewed household skip or mute, a CC0 signed Hub contribution, a curator endorsement, and a mirrored dataset.
sidebar:
  order: 4
---

> Backed by [federation architecture](/cleanyfin/research/federation/) and [taxonomy and data model](/cleanyfin/research/taxonomy/). See also [Data Model](/cleanyfin/design/data-model/), [Architecture](/cleanyfin/design/architecture/), and [On-TV Quick-Mark](/cleanyfin/design/tv-quick-mark/).

Cleanyfin separates fast, zero-friction **capturing** while watching from deliberate **reviewing**, **moderation**, and **curation** afterward. That keeps movie night uninterrupted while protecting households from unvetted or vandalized filters.

## 1. Capturing while watching

Four marking surfaces feed the same household capture store on your Jellyfin server:

- **Jellyfin Web OSD:** Click the Cleanyfin control in the video player bar, press `Shift+M` for an instant timestamp mark, or press `Shift+S` to start and close a scene span.
- **Phone shortcut (`/cleanyfin`):** Open `/cleanyfin` from your phone home screen (QR code in Jellyfin plugin settings) to tap **Mark**, pick a rough category, or start/stop a span against whatever is playing in the household.
- **Google TV / Android TV Quick-Mark:** Press your configured spare remote button to open the on-screen Quick-Mark drawer (capture, start/end scene span, or scan an offline QR code that arms a 3-minute phone handoff) or fire a silent instant mark. Holding the button in **Show a menu** mode jumps straight to the QR code and arms the 3-minute handoff; holding it in **Mark instantly** mode opens the menu.
- **Standalone PWA (`pwa/`):** Optional browser app for marking directly against Jellyfin `/Sessions` and submitting to a Hub.

All timestamps are stored as **integer milliseconds relative to the release**, and no audio, video, screenshot, or subtitle text is ever transmitted to a Hub (R01).

## 2. Reviewing scenes (`/cleanyfin/review`) and the tools behind it (`/cleanyfin/tools`)

After the movie (or via the 3-minute phone handoff), a household reviewer opens `/cleanyfin/review` on a phone or computer. That page covers step 1. Everything after it is in `/cleanyfin/tools`, which is laid out for a computer.

1. **Trim, approve and turn on:** Open each saved moment, drag its two handles to the exact start and end, pick the category (`profanity`, `sexual_dialogue`, `sex_scene`, `nudity`, `violence`, `gore`, `disturbing`, `substance_use`, `crude`), severity (`0` to `3`), and action (`skip`, `mute`, or `mark`), then approve it and turn the approved scenes on for household playback (per-viewer skips via `MediaSegmentsActionFilter` and live Web/TV profanity muting via `/mutes`).
2. **Suggestion-only subtitle scan with SDH/homograph guardrails (R10):** Reviewers can scan local subtitles for profanity suggestions. The scanner applies SDH (hearing-impaired bracketed/speaker-label) and homograph guardrails to cut false positives, and every match enters the review queue strictly as a proposal until a human accepts it.
3. **Provisional 15-second local audio preview (R16):** Reviewers can listen to a bounded 15-second local FFmpeg audio preview (`GET /Cleanyfin/marking/items/{itemId}/audio-preview`, `Cache-Control: no-store`, zero files written to disk, strictly inside the household Jellyfin server) to verify whether a spoken line actually needs muting or tightening. The review page offers the same sound when a browser cannot play the movie file. After a drag or a tap, the page never leaves the old picture up as if it were the new moment: it covers it and shows an unstored local still of the chosen moment (`GET /Cleanyfin/marking/items/{itemId}/still`) until the video is there.
4. **Inspect and vote on Hub segments:** When a Hub is configured, Tools fetches matching community segments using 5-character k-anonymity hash-prefix queries so reviewers can compare them against local marks and cast signed **upvote (`+1`)** or **downvote (`-1`)** signals (`POST /Cleanyfin/marking/items/{itemId}/hub-vote`) using their per-user Ed25519 key.
5. **Rights-safe CC0-1.0 batch sharing to the Hub:** Sharing accepted household marks (`POST /Cleanyfin/marking/items/{itemId}/share-hub`) requires explicit **CC0-1.0** confirmation and automatically excludes any mark tagged `external-import` (imported from third-party filter files such as CC BY-NC-SA `.mcf` lists) so only rights-clear original household marks enter the public CC0 corpus (R15). Eligible marks are submitted in signed batches of up to 100 per call via `POST /api/v1/segments/batch` (falling back automatically to sequential `POST /api/v1/segments` when talking to older Hubs returning 404 or 405), relying on Hub natural-key deduplication and per-user Ed25519 signing (`cleanyfin-request-v1`).
6. **Private Movie Catalog discovery and opt-in title linking:** Tools can download the Hub's full ETag-cached catalog (`GET /api/v1/catalog`) and match your movie locally inside Jellyfin (`GET /Cleanyfin/marking/items/{itemId}/hub-candidates`) to discover other rips of the same film without ever telling the Hub which title you own. Reviewers who share marks can also opt in to publish a signed title link (`POST /Cleanyfin/marking/items/{itemId}/publish-title` -> `POST /api/v1/releases/title`) so other households can discover that release in the catalog.
7. **Cross-rip alignment (v1 fixed offset and v2 zero-second-SRT auto-align, R04):**
   - **Zero-second-SRT auto-align (`POST /Cleanyfin/marking/items/{itemId}/hub-align-auto`):** When a candidate release from the Private Movie Catalog already has approved Hub segments, Tools can align your local copy using only your local subtitle track plus the candidate's metadata and runtime, computing a versioned v2 affine or piecewise calibration (`POST /api/v1/calibrations/v2`) with exact duration checks.
   - **Two-subtitle comparison (`hub-calibrate-preview` / `hub-calibrate`):** Reviewers can also compare a local subtitle track against another rip's `.srt`/`.vtt` file strictly inside Jellyfin (`SubtitleAlignment.cs`) to compute a fixed millisecond offset or affine/piecewise mapping and publish a signed metadata-only calibration (`POST /api/v1/calibrations` or `POST /api/v1/calibrations/v2`).
8. **Export portable files:** Download **MovieContentFilter `.mcf` (1.1.0)** or **Kodi/MPlayer `.edl`** files directly from Tools or from the Hub's embedded Web UI (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`).

## 3. Hub moderation and embedded Web UI (`/`)

Every Go Hub serves a zero-external-dependency Web UI at `/` with three tabs: **Overview and Lookup**, **Curators**, and **Console**.

| Mechanism | Shipped rule | Why |
| --- | --- | --- |
| **Per-key Ed25519 identity** | Writes are signed with `cleanyfin-request-v1` (method, path, timestamp, nonce, body SHA-256). No email or password account is required. | Prevents spoofing and replay without collecting personal data. |
| **Browser WebCrypto signing** | The **Console** tab signs requests locally in browser memory using the WebCrypto Ed25519 API. Private keys are never transmitted to the server. | Safe moderation and curator management from any browser without installing CLI tools. |
| **Moderator approval** | New submissions start `pending` and are never served by default until a configured moderator (`CLEANYFIN_MODERATOR_KEYS`) marks them `approved` (per segment or across a whole release via `POST /api/v1/releases/{fingerprint}/status`). | Stops unvetted or hostile skips from reaching households. |
| **Optional invite-only policy** | Setting `CLEANYFIN_SUBMISSION_POLICY=verified` restricts new submissions (single, batch, calibrations, title links) to `verified` contributors and moderators. | Lets public or community Hubs defend against anonymous spam waves without adding account walls. |
| **Verified-voter takedown quorum** | Taking down an `approved` segment (`approved -> hidden`) requires at least `CLEANYFIN_HIDE_QUORUM` verified/moderator downvotes and more verified downvotes than upvotes. | Prevents unilateral takedowns while keeping vandalism easy to reverse. |
| **Permanent DMCA / emergency takedowns** | Moderators can issue permanent takedowns via `POST /api/v1/takedowns` (recorded in the `takedown` table), permanently deleting the targeted segments (along with their votes, curator endorsements, and orphaned v2 calibrations or release titles) and blocking re-submission with HTTP `451`. | Supports DMCA §512 and emergency abuse compliance cleanly. |
| **Moderator audit log** | Every status, trust, release, and takedown action is appended to `moderation_log` and readable only via signed moderator requests to `GET /api/v1/moderation/log` on the upstream Hub (non-moderators and read-only mirrors receive HTTP `403`, and replies set `Cache-Control: private, no-store`). | Gives Hub moderators a private, auditable record of governance decisions without exposing moderation notes publicly. |
| **Rate limits and size caps** | Per-IP and per-key write rate limits, new-key row budgets, batch cap (up to 200 segments per Hub HTTP call), span caps (at most 10 minutes and 20% of runtime), and optional SQLite `CLEANYFIN_MAX_DB_BYTES` guard. | Protects self-hosted Hubs on modest hardware. |

## 4. Curators, self-syncing mirrors, and signed Git bundles (R09)

- **Curator Directory:** Verified contributors and moderators can publish a handle, display name, and bio on the Hub, then endorse or lock approved segments. Households copy handles from the Hub's **Curators** tab into Jellyfin's `SubscribedCurators` setting (and can optionally enable `CuratorsOnly`).
- **Zero-trust precedence:** The Jellyfin plugin enforces precedence locally in this order: **household marks > subscribed curator locked segments > subscribed curator endorsed segments > general approved community segments**, scoped per category so an excluded category can never suppress an allowed one.
- **Self-syncing read-only mirrors:** Anyone can mirror a Hub using `docker-compose.mirror.yml` (`CLEANYFIN_READ_ONLY=true` and `CLEANYFIN_MIRROR_SOURCE=<upstream>`). Mirrors sync atomically on a 15-minute schedule across all six dump endpoints (`/api/v1/dump`, `/api/v1/calibrations/dump`, `/api/v1/calibrations/v2/dump`, `/api/v1/releases/title/dump`, `/api/v1/curators/dump`, and `/api/v1/curators/endorsements/dump`) and refuse to overwrite a writable Hub database.
- **Signed Git curator bundles (`cleanyfin-curator-bundle-v1`):** Curators can export their endorsed segments and calibrations into a deterministic, timestamp-free, Ed25519-signed JSON file suitable for Git hosting:

```bash
hubctl export-bundle -db /data/cleanyfin.db -curator family-safe -key curator.pem -out family-safe.bundle.json
hubctl verify-bundle -in family-safe.bundle.json
```

Verification enforces exact canonical JSON bytes, sorted order, keyId-to-publicKey binding, SHA-256 payload digest, and Ed25519 signature checks before trusting any bundle.

## 5. Automation gate (R10)

Automated subtitle word-list scans stay strictly **suggestion-only**: scanned matches enter a household's review queue and never become active Jellyfin skips, live mutes, or Hub submissions until a human reviewer explicitly confirms and approves them. The [edge finder](/cleanyfin/design/edge-finder/) follows the same rule: it fills suggested start and end times on camera cuts in `/cleanyfin/review` without saving any marks until a person approves them.
