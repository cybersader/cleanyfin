<div align="center">

<img src="assets/logo-card.svg" alt="cleanyfin logo" width="128" height="128" />

# cleanyfin

### Watch what you *want* to watch.

An open-source, self-hosted **content-filtering layer for [Jellyfin](https://jellyfin.org)** that lets households skip or mute unwanted scenes (profanity, violence, nudity, and more) backed by a **federated, crowdsourced database of tagged segments**.

**ClearPlay/VidAngel style viewing, SponsorBlock crowdsourcing, and DMCA-safe metadata-only distribution.**

[![docs](https://github.com/cybersader/cleanyfin/actions/workflows/deploy-docs.yml/badge.svg)](https://cybersader.github.io/cleanyfin/)
[![server CI](https://github.com/cybersader/cleanyfin/actions/workflows/server-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/server-ci.yml)
[![plugin CI](https://github.com/cybersader/cleanyfin/actions/workflows/plugin-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/plugin-ci.yml)
[![TV Companion CI](https://github.com/cybersader/cleanyfin/actions/workflows/tv-companion-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/tv-companion-ci.yml)
[![Jellyfin 10.11 | 12.4](https://img.shields.io/badge/Jellyfin-10.11%20%7C%2012.4-00A4DC?logo=jellyfin&logoColor=white)](https://jellyfin.org)
[![code: AGPL-3.0](https://img.shields.io/badge/code-AGPL--3.0-blue.svg)](LICENSE)
[![data: CC0-1.0](https://img.shields.io/badge/data-CC0--1.0-lightgrey.svg)](DATA-LICENSE)

[Documentation](https://cybersader.github.io/cleanyfin/) | [How it works](#how-it-works) | [Quick start](#quick-start) | [What's shipped](#whats-shipped) | [Roadmap](https://cybersader.github.io/cleanyfin/project/roadmap/) | [Contributing](#contributing)

</div>

---

> **Ready for self-hosting and household dogfooding.** The full four-stack platform is built, tested, and CI-green across Jellyfin `10.11` and `12.4`: the Go Hub with embedded Web UI and self-syncing mirrors, the C# Jellyfin plugin with in-player Web OSD and built-in capture/review pages, the Kotlin Google TV Quick-Mark companion app, and automated GitHub Releases.

## Why

Watching movies and shows on your own Jellyfin server should not require taking whatever happens to be in them. Cleanyfin lets households mark, review, and skip objectionable scenes on copies they already own, using an open, self-hosted dataset that anyone can mirror or curate.

The filtering data is **crowdsourced and federated**: people mark timestamps while watching, reviewers refine exact spans and vote on community marks, households can subscribe to trusted **curators**, and anyone can run a read-only **mirror** or publish Ed25519-signed curator bundles in Git.

## The rule that keeps it legal

Cleanyfin distributes **only timestamps, categories, and edit decisions**. It never hosts, copies, transcodes, or transmits a single frame of audio or video, and it never touches DRM. Filters apply in real time to the media copy you already own inside your own player. That follows the line U.S. law drew in the [Family Movie Act of 2005](https://www.copyright.gov/legislation/pl109-9.html), which separates metadata-only filtering (ClearPlay) from decrypting and re-streaming copyrighted files (VidAngel). See the [legal deep-dive](https://cybersader.github.io/cleanyfin/research/legal/).

## How it works

```text
  Marking Surfaces                                   Jellyfin Server (10.11 / 12.4)
  +-------------------------------------+            +----------------------------------------+
  | Jellyfin Web OSD (Shift+M / Shift+S)|----------->| Cleanyfin C# Plugin                    |
  | Phone Capture (/cleanyfin)          |            |  - Household capture & /review editor  |
  | Google TV Quick-Mark APK (remote)   |            |  - Local subtitle cross-rip alignment  |
  | Standalone Marking PWA (pwa/)       |            |  - Per-user Ed25519 Hub voting/sharing |
  +-------------------------------------+            |  - IMediaSegmentProvider (native skips)|
                                                     |  - Multi-mirror failover (up to 5 URLs)|
                                                     +-------------------+--------------------+
                                                                         |
                                      k-anonymity hash-prefix lookups    |   signed writes
                                      (SHA-256 prefix, R08)              |   (cleanyfin-request-v1)
                                                                         v
                                                     +----------------------------------------+
  Community & Federation                             | Cleanyfin Go Hub (cleanyfin-api)       |
  +-------------------------------------+            |  - SQLite WAL (concurrent read pool)   |
  | Self-Syncing Read-Only Mirrors      |<-- /dump --|  - Embedded Web UI & Curator Directory |
  | (docker-compose.mirror.yml)         |            |  - Browser WebCrypto Ed25519 console   |
  | Signed Git Curator Bundles (hubctl) |            |  - .mcf (1.1.0) & Kodi .edl exports    |
  +-------------------------------------+            +----------------------------------------+
```

- **Native Jellyfin Media Segments:** The plugin implements `IMediaSegmentProvider` for Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10), emitting skips natively to Jellyfin Web, Wholphin, and other Media Segments clients.
- **Release-relative fingerprints and cross-rip alignment:** Segments key on the OpenSubtitles moviehash (`osh:`) so tags line up across copies of the same release. When two rips differ by an intro or studio logo, `/cleanyfin/review` compares local subtitle cue timestamps on your server to compute the offset and publish a signed calibration.
- **Privacy by default (k-anonymity):** The plugin queries `/api/v1/segments/hash/{prefix}` using only a short SHA-256 prefix of the fingerprint and filters matches locally, so a Hub never learns the exact title you are watching.
- **Super-easy self-hosting:** A Hub is one static Go binary backed by a single SQLite file in WAL mode, and a read-only mirror is one `docker compose` file pointed at any upstream Hub URL.

Full design: [Architecture](https://cybersader.github.io/cleanyfin/design/architecture/), [Contribution Workflows](https://cybersader.github.io/cleanyfin/design/contribution-workflows/), and [Data Model](https://cybersader.github.io/cleanyfin/design/data-model/).

## Quick start

### 1. Install the Jellyfin plugin

Add the Cleanyfin plugin repository URL in **Jellyfin Dashboard > Plugins > Repositories**:

```text
https://cybersader.github.io/cleanyfin/manifest.json
```

Install **Cleanyfin** from the catalog and restart Jellyfin. The manifest publishes separate packages for Jellyfin `10.11` and `12.4`. You can run Cleanyfin completely offline for household-only marking by leaving the Hub URL blank, or point it at one or more Hubs and fallback mirrors.

### 2. Run a Hub or a turnkey read-only mirror

Run your own writable Hub (includes the embedded Web UI, Curator Directory, `.mcf`/`.edl` exporter, and browser WebCrypto moderation console at `http://localhost:8080/`):

```bash
git clone https://github.com/cybersader/cleanyfin && cd cleanyfin
docker compose up -d --build
curl http://localhost:8080/healthz   # -> ok
```

Or deploy a zero-config, self-syncing read-only mirror backed by any upstream Hub:

```bash
CLEANYFIN_MIRROR_SOURCE=https://your-upstream-hub.example.org \
  docker compose -f docker-compose.mirror.yml up -d
```

### 3. Mark from the couch or browser

- **Jellyfin Web:** Click the Cleanyfin icon in the video player bar or press `Shift+M` (quick mark) and `Shift+S` (start/end scene span).
- **Phone or computer:** Scan the QR code in Jellyfin's Cleanyfin plugin settings to open `/cleanyfin` for 1-tap marking, or `/cleanyfin/review` to trim bounds, compare subtitles, vote on Hub segments, and publish skips.
- **Android TV / Google TV:** Sideload the **Cleanyfin Quick-Mark** APK from [GitHub Releases](https://github.com/cybersader/cleanyfin/releases) to bind a spare remote button to an on-screen Quick-Mark menu (with offline QR phone handoff) or silent instant marking. See [On-TV Quick-Mark & Phone Handoff](https://cybersader.github.io/cleanyfin/design/tv-quick-mark/).

## What's shipped

| Component | What it does | Status |
|---|---|---|
| **`server/`** (Go Hub & `hubctl`) | Single static binary on SQLite WAL with a concurrent read pool, Ed25519-signed submit/vote/calibration/curator routes, moderator approval with verified-voter takedown quorum, k-anonymity hash-prefix lookups, embedded Web UI + Curator Directory + browser WebCrypto console at `/`, self-syncing read-only mirror mode (`CLEANYFIN_MIRROR_SOURCE`), and deterministic Ed25519-signed Git curator bundles (`hubctl export-bundle` / `verify-bundle`). | Built, race-tested, CI-green |
| **`plugin/` & `delivery/`** (C# Jellyfin plugin) | Dual-target Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10) plugin: `IMediaSegmentProvider` with up to 5 failover Hub/mirror URLs, opt-in R04 cross-rip calibration lookup, R09 curator lock precedence, in-player Web OSD injection, built-in `/cleanyfin` capture and `/cleanyfin/review` pages, local subtitle-cue timing alignment, signed in-Review Hub voting/sharing, and `.mcf` (1.1.0) / `.edl` exports. | Built, 170+ tests on both targets, CI-green |
| **`tv-companion/`** (Kotlin Android TV / Google TV) | `Cleanyfin Quick-Mark` companion APK using Jellyfin Quick Connect, Android Keystore (AES-256-GCM) token storage, minimal `AccessibilityService` key listener, focusable Quick-Mark drawer with offline ISO/IEC 18004 QR phone handoff, and Silent Instant Mark mode. | Built, unit-tested, CI-green |
| **`pwa/`** (TypeScript / Vite) | Standalone browser marking app that connects directly to Jellyfin `/Sessions` and submits signed segments. | Built, tested, CI-green |
| **`docs/` & `tools/release/`** | Astro + Starlight documentation site published to GitHub Pages, plus automated tag-driven GitHub Releases (`release.yml`) for plugin ZIPs, `manifest.json`, multi-arch GHCR Hub images, `hubctl` tarballs, and signed TV APKs. | Live and CI-green |

## Built on and interoperates with

Cleanyfin builds on [SponsorBlock](https://github.com/ajayyy/SponsorBlockServer) (crowdsourcing and k-anonymity lookups), [Intro Skipper](https://github.com/intro-skipper/intro-skipper) (Jellyfin Media Segment provider patterns), [MovieContentFilter](https://github.com/delight-im/MovieContentFilter) (`.mcf` 1.1.0 export), [Kodi EDL](https://kodi.wiki/view/Edit_decision_list) (portable mute and cut edit lists), and [OpenSubtitles moviehash](https://opensubtitles.github.io/oshash/) (release-relative fingerprinting). See [Prior Art](https://cybersader.github.io/cleanyfin/project/prior-art/).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for the four-stack development setup (Go, C#/.NET, Web/Docs, and Kotlin/Android TV) and local CI checks. All community segment contributions must be eligible for dedication under CC0-1.0.

## Licensing

- **Code** (server, plugin, delivery libraries, TV app, PWA, tooling): **AGPL-3.0-or-later** (see [`LICENSE`](LICENSE)).
- **Dataset** (crowdsourced content segments and calibrations): **CC0-1.0** public-domain dedication (see [`DATA-LICENSE`](DATA-LICENSE)).

Timestamp and category metadata are factual, so CC0 maximizes federation and reuse while AGPL keeps server improvements open.

---

<div align="center">
<sub>cleanyfin is not affiliated with Jellyfin, ClearPlay, VidAngel, or SponsorBlock. It filters media you already own and never hosts, transcodes, or distributes copyrighted content.</sub>
</div>
