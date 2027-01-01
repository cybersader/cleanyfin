<div align="center">

<img src="assets/logo-card.svg" alt="cleanyfin logo" width="128" height="128" />

# cleanyfin

### Watch what you *want* to watch.

Skip the scenes your household doesn't want to see, on your own [Jellyfin](https://jellyfin.org) server.

<img src="assets/demo/skip.webp" width="900" alt="The same film for two viewers. On the left, the unfiltered profile watches a squirrel swat a butterfly. On the right, the Kids profile jumps past that scene." />

<sub>The same movie for two people in one household. The movie file never changes.</sub>

[Get started](#quick-start) | [More screens](#more-screens) | [Documentation](https://cybersader.github.io/cleanyfin/) | [What's shipped](#whats-shipped) | [Roadmap](https://cybersader.github.io/cleanyfin/project/roadmap/)

[![docs](https://github.com/cybersader/cleanyfin/actions/workflows/deploy-docs.yml/badge.svg)](https://cybersader.github.io/cleanyfin/)
[![server CI](https://github.com/cybersader/cleanyfin/actions/workflows/server-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/server-ci.yml)
[![plugin CI](https://github.com/cybersader/cleanyfin/actions/workflows/plugin-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/plugin-ci.yml)
[![TV Companion CI](https://github.com/cybersader/cleanyfin/actions/workflows/tv-companion-ci.yml/badge.svg)](https://github.com/cybersader/cleanyfin/actions/workflows/tv-companion-ci.yml)
[![Jellyfin 10.11 | 12.4](https://img.shields.io/badge/Jellyfin-10.11%20%7C%2012.4-00A4DC?logo=jellyfin&logoColor=white)](https://jellyfin.org)
[![code: AGPL-3.0](https://img.shields.io/badge/code-AGPL--3.0-blue.svg)](LICENSE)
[![data: CC0-1.0](https://img.shields.io/badge/data-CC0--1.0-lightgrey.svg)](DATA-LICENSE)

</div>

---

> **This is early.** The demos show the current `main` branch on a test server. The released [v0.2.0](https://github.com/cybersader/cleanyfin/releases/tag/v0.2.0) doesn't have the per-person profiles or the camera-cut snapping yet. Skipping on a real TV hasn't been properly tested, so don't rely on it for kids yet.

## How you use it

### 1. Mark a scene while you watch

In Jellyfin's web player, press <kbd>Shift</kbd>+<kbd>S</kbd> when a scene starts and again when it ends.

<img src="assets/demo/mark.webp" width="720" alt="Marking a scene in Jellyfin's web player: a note says the scene is being recorded, then that it was saved for review." />

Watching on the TV instead? Open `/cleanyfin` on your phone to start, tag, and stop a scene without pausing the movie, or bind a spare button on your Google TV remote.

<img src="assets/demo/phone-mark.webp" width="300" alt="Marking a scene from a phone while Big Buck Bunny plays: a finger taps Start scene, tags it as Violence, and taps Stop scene to save it." />

### 2. Trim it on your phone

Drag the ends, which snap to camera cuts. Preview the skip, then approve it and turn it on.

<img src="assets/demo/trim.webp" width="300" alt="A finger drags both ends of a scene on a phone until they snap to camera cuts, previews the skip and approves it." />

### 3. Everyone gets their own filters

Assign **Kids**, **Teens**, **Adults (Unfiltered)**, or custom category rules to each Jellyfin account. Their player jumps past the scenes their profile filters, as in the demo at the top.

<img src="assets/demo/profiles.webp" width="760" alt="Setting per-viewer filter profiles in Cleanyfin: assigning Adults (Unfiltered) and Kids to household accounts, saving, and adjusting the nine category severity levels." />

## More screens

### Desktop editor and tools (`/cleanyfin/tools`)

When you want finer control than the phone trimmer, `/cleanyfin/tools` adds frame-by-frame stepping, local audio auditioning, subtitle profanity scanning, cross-rip calibration, `.mcf` and `.edl` import and export, and optional CC0 sharing to a Hub.

<img src="assets/demo/tools.png" width="820" alt="Cleanyfin Tools desktop editor showing Big Buck Bunny with frame-stepping controls, audio auditioning, start and end timestamps, category, severity, and approve or reject buttons." />

### Google TV companion (`tv-companion/`)

The Android TV app lets you mark scenes with a spare remote button and checks at a glance whether Cleanyfin is on in Jellyfin and ready for that TV. Captured on a TV-sized Android emulator connected to a local test server.

<img src="assets/demo/tv-settings.png" width="760" alt="Cleanyfin Google TV app settings showing green status indicators for the Jellyfin plugin and the LivingRoomTV player, plus setup guidance for automatic skipping." />

### Self-hosted Hub console (`cleanyfin-api`)

Sharing is optional, and anyone can run a Hub. The Go server ships with an embedded web interface for looking up release fingerprints, exporting `.mcf` or `.edl` files directly, browsing curators, and moderating signed submissions.

<img src="assets/demo/hub.png" width="760" alt="Cleanyfin Hub web interface showing live segment counts, a release fingerprint lookup with three approved segments, and Export .mcf and Export .edl buttons." />

## Good to know

- **Your movies aren't edited.** Cleanyfin stores times and categories. The player does the skipping.
- **Your player has to support it.** Skipping uses Jellyfin's Media Segments, which some apps ignore. A determined viewer can also get around it, so use Jellyfin's library permissions for anything a child must not reach.
- **Sharing is optional.** Households can share marks through a server called a Hub, which anyone can run. If you connect one, its marks can apply without your review. Leave the Hub address empty to use only your own.
- **Marks belong to one exact file.** Another copy of the same movie may need its times shifted first.
- **Most of the code is written with AI help.** The author sets the design and the rules.

## What stays local

Cleanyfin applies filters during playback. It never creates a fixed edited copy, bypasses DRM, or sends audio, video, images or subtitle text to a Hub (R01). On `main`, an authorized household reviewer can listen to a local WAV preview of up to 15 seconds decoded in memory without saving a file (R16), the review page shows small stills of the movie that are never saved (R16), and the local edge finder decodes a short stretch of video in memory to find camera cuts (R20). Analysis stays inside the household by default; sending up to 24 small scene stills to an outside OpenAI-compatible picture model requires an administrator to configure that model and change the outside rule from **Never** (default) to **Ask each time** or **Always** (R20). See the [decisions](docs/src/content/docs/project/decisions.md) and [legal background](https://cybersader.github.io/cleanyfin/research/legal/).

## How it works

```text
  Marking Surfaces                                   Jellyfin Server (10.11 / 12.4)
  +-------------------------------------+            +----------------------------------------+
  | Jellyfin Web OSD (Shift+M / Shift+S)|----------->| Cleanyfin C# Plugin                    |
  | Phone Capture (/cleanyfin)          |            |  - Household capture, /review & /tools |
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
- **Matching copies:** The plugin identifies a release by its OpenSubtitles moviehash (`osh:`). Reviewers can compare subtitle timings locally and submit a calibration to map scenes between copies.
- **Lookup privacy:** For ordinary segment reads the plugin sends the first five hex characters of the fingerprint's SHA-256 hash to `/api/v1/segments/hash/{prefix}` and matches the returned bucket locally. This reduces disclosure, but a small bucket can still identify a release. Sharing marks, linking a title or submitting a calibration intentionally publishes exact release identifiers to the Hub.
- **Self-hosting:** The Hub runs as a Go binary backed by SQLite in WAL mode. A read-only mirror can sync from an upstream Hub.

Full design: [Architecture](https://cybersader.github.io/cleanyfin/design/architecture/), [Contribution Workflows](https://cybersader.github.io/cleanyfin/design/contribution-workflows/), and [Data Model](https://cybersader.github.io/cleanyfin/design/data-model/).

## Quick start

### 1. Install the Jellyfin plugin

Add the Cleanyfin plugin repository URL in **Jellyfin Dashboard > Plugins > Repositories**:

```text
https://cybersader.github.io/cleanyfin/manifest.json
```

Install **Cleanyfin** from the catalog and restart Jellyfin. The manifest publishes separate packages for Jellyfin `10.11` and `12.4`. For household-only marking, clear **cleanyfin hub URLs (optional)** in the plugin settings. Otherwise, list the primary Hub first, followed by any fallback mirrors.

### 2. Set up playback for each viewer

Enable skipping **Commercial** segments in a compatible player. That is the plugin's default skip type. With the [plugin built from `main`](plugin/README.md#build), sign in as a household admin at `/cleanyfin/profiles` on your Jellyfin server. Assign **Kids**, **Teens**, **Adults (Unfiltered)** or custom rules to each account, then select **Save profile settings**. You can also use Jellyfin parental ratings for unassigned accounts. Start playback again as that viewer to try the rules. Players can ignore these cooperative filters.

### 3. Optionally run a Hub or read-only mirror

Run your own writable Hub (includes the embedded Web UI, Curator Directory, `.mcf`/`.edl` exporter, and browser WebCrypto moderation console at `http://localhost:8080/`):

```bash
git clone https://github.com/cybersader/cleanyfin && cd cleanyfin
docker compose up -d --build
curl http://localhost:8080/healthz   # -> ok
```

Or deploy a zero-config, self-syncing read-only mirror backed by any upstream Hub:

```bash
CLEANYFIN_MIRROR_SOURCE=https://your-upstream-hub.example.org \
  docker compose -f docker-compose.mirror.yml up -d --build
```

### 4. Mark from the couch or browser

- **Jellyfin Web:** Click the Cleanyfin icon in the video player bar or press `Shift+M` (quick mark) and `Shift+S` (start/end scene span).
- **Phone or computer:** Scan the QR code in Jellyfin's Cleanyfin plugin settings to open `/cleanyfin` for 1-tap marking, `/cleanyfin/review` to trim, approve and turn on the scenes you marked, or (on `main`) `/cleanyfin/tools` to scan subtitles, import and export filters, and share with a Hub.
- **Android TV / Google TV:** Sideload the **Cleanyfin Quick-Mark** APK from [GitHub Releases](https://github.com/cybersader/cleanyfin/releases) to bind a spare remote button to an on-screen Quick-Mark menu (with offline QR phone handoff) or silent instant marking. See [On-TV Quick-Mark & Phone Handoff](https://cybersader.github.io/cleanyfin/design/tv-quick-mark/).

## What's shipped

### Released in v0.2.0 (`3948902`)

- The [Jellyfin plugin](plugin/README.md) supports 10.11 and 12.4, native Media Segments, Web player controls, household capture and review, signed Hub contributions, curator preferences and offset-based release calibration.
- The [Go Hub](server/README.md) includes a Web console, signed moderation, public dumps, self-syncing mirrors and the `hubctl` command-line tool. The [standalone marking app](pwa/README.md) can submit signed segments.
- The [TV companion](tv-companion/README.md) lets you mark a scene with a remote or hand it off to a phone.

### Merged on `main` after v0.2.0 (unreleased; not yet tried end-to-end on a real screen)

- Per-viewer profiles at `/cleanyfin/profiles` control native skips and live profanity muting in Jellyfin Web. The [experimental Google TV companion](tv-companion/README.md#mute-words-on-this-tv-experimental) uses the plugin's millisecond `/Cleanyfin/marking/tv-clock` for live muting.
- The Private Movie Catalog downloads the full public release index, revalidates it with an ETag and matches titles locally. Tools (`/cleanyfin/tools`) can auto-align from one local subtitle track without a second SRT. Version 2 calibrations support speed and offset changes across a whole copy (affine) or separate intervals (piecewise).
- Tools (`/cleanyfin/tools`) requires CC0-1.0 confirmation for signed batch sharing and excludes external imports. Hub hardening (Wave A) adds verified-only submissions, pending limits, release-wide moderation, permanent emergency takedowns and WAL-safe backups.

## Built on and interoperates with

Cleanyfin builds on [SponsorBlock](https://github.com/ajayyy/SponsorBlockServer) (crowdsourcing and k-anonymity lookups), [Intro Skipper](https://github.com/intro-skipper/intro-skipper) (Jellyfin Media Segment provider patterns), [MovieContentFilter](https://github.com/delight-im/MovieContentFilter) (`.mcf` 1.1.0 export), [Kodi EDL](https://kodi.wiki/view/Edit_decision_list) (portable mute and cut edit lists), and [OpenSubtitles moviehash](https://opensubtitles.github.io/oshash/) (release-relative fingerprinting). See [Prior Art](https://cybersader.github.io/cleanyfin/project/prior-art/).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for the four-stack development setup (Go, C#/.NET, Web/Docs, and Kotlin/Android TV) and local CI checks. All community segment contributions must be eligible for dedication under CC0-1.0.

## Demo footage

The demos use *Big Buck Bunny*, (c) copyright 2008, [Blender Foundation](https://www.bigbuckbunny.org), under [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/). See [assets/demo](assets/demo/README.md).

## Licensing

- **Code** (server, plugin, delivery libraries, TV app, PWA, tooling): **AGPL-3.0-or-later** (see [`LICENSE`](LICENSE)).
- **Dataset** (crowdsourced content segments and calibrations): **CC0-1.0** public-domain dedication (see [`DATA-LICENSE`](DATA-LICENSE)).

Timestamp and category metadata are factual, so CC0 maximizes federation and reuse while AGPL keeps server improvements open.

---

<div align="center">
<sub>cleanyfin is not affiliated with Jellyfin, ClearPlay, VidAngel, or SponsorBlock.</sub>
</div>
