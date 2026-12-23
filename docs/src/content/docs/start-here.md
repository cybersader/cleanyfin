---
title: Start here
description: A five-minute orientation to installing, self-hosting, and using cleanyfin across Jellyfin, Web, phone, and Google TV.
sidebar:
  order: 0
---

**Cleanyfin is an open-source, self-hosted content-filtering layer for Jellyfin, backed by a federated, crowdsourced database of tagged content segments.** You can run it strictly inside your household with zero external servers, or connect to community Hubs, self-syncing read-only mirrors, and trusted curators.

## Quick install

1. **Install the Jellyfin plugin:** In **Jellyfin Dashboard > Plugins > Repositories**, add `https://cybersader.github.io/cleanyfin/manifest.json`, install **Cleanyfin**, and restart Jellyfin. Automated releases publish compatible builds for both Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10).
2. **Choose household-only or Hub-connected mode:**
   - **Household-only:** Leave **Hub URL** blank in Cleanyfin plugin settings. Marks stay strictly on your Jellyfin server.
   - **Self-hosted Hub:** Run `docker compose up -d --build` from the repo root (or pull the multi-arch `ghcr.io/cybersader/cleanyfin-api` image) to start a Hub with its embedded Web UI, Curator Directory, `.mcf`/`.edl` exporter, and browser WebCrypto console at `/`.
   - **Turnkey read-only mirror:** Point `docker-compose.mirror.yml` at any upstream Hub with `CLEANYFIN_MIRROR_SOURCE=https://upstream.example.org`, then list up to five comma-separated Hub and mirror URLs in Jellyfin plugin settings for automatic read failover.
3. **Mark and review scenes:**
   - **Jellyfin Web:** Click the Cleanyfin control in the video player bar, or press `Shift+M` (mark now) and `Shift+S` (start/end scene span).
   - **Phone and computer:** Scan the QR code in Jellyfin's Cleanyfin settings to open `/cleanyfin` for 1-tap marking, or open `/cleanyfin/review` to refine timestamps, compare local subtitle tracks for cross-rip calibration, vote on community segments, share accepted marks to your Hub, and export `.mcf` or `.edl` files.
   - **Android TV / Google TV:** Sideload the **Cleanyfin Quick-Mark** APK from GitHub Releases to bind a spare remote key to an on-screen Quick-Mark menu (with offline QR phone handoff) or silent instant mark.

## What is shipped right now

- **Go Hub (`server/`):** SQLite WAL database with a concurrent read pool, k-anonymity hash-prefix queries (`R08`), Ed25519-signed writes, moderator approval with verified-voter takedown quorum, embedded Web UI at `/`, self-syncing mirror mode, and deterministic signed Git curator bundles via `hubctl`.
- **C# Jellyfin Plugin (`plugin/` and `delivery/`):** Native `IMediaSegmentProvider` on Jellyfin `10.11` and `12.4`, multi-mirror read failover, opt-in R04 cross-rip calibration fallback, R09 curator lock precedence, in-player Web OSD injection, local subtitle-cue timing alignment, and signed in-Review Hub voting and sharing.
- **Google TV Companion (`tv-companion/`):** Quick Connect login with Android Keystore token storage, minimal Accessibility key listener, focusable Quick-Mark drawer with offline QR code, and 3-minute per-user phone handoff.

Native Jellyfin Media Segments are best-effort cooperative skips controlled by the player (for example, Wholphin and Jellyfin Web). Server-side bypass-resistant enforcement remains on the longer-term [roadmap](/cleanyfin/project/roadmap/).

## Where to read next

| If you want to learn about | Read |
| --- | --- |
| The four-stack architecture and failover | [Architecture](/cleanyfin/design/architecture/) |
| Marking, review, cross-rip calibration, voting, and curators | [Contribution Workflows](/cleanyfin/design/contribution-workflows/) |
| Google TV remote quick-mark and platform matrix | [On-TV Quick-Mark & Phone Handoff](/cleanyfin/design/tv-quick-mark/) |
| Segment schema and fingerprint keying | [Data Model](/cleanyfin/design/data-model/) |
| The why and the Family Movie Act legal line | [The Problem](/cleanyfin/vision/problem/) and [Legal deep-dive](/cleanyfin/research/legal/) |
| Roadmap, decisions, and open questions | [Roadmap](/cleanyfin/project/roadmap/), [Decisions](/cleanyfin/project/decisions/), and [Open Questions](/cleanyfin/project/open-questions/) |

## How to help

Read the [Contributor Guide](https://github.com/cybersader/cleanyfin/blob/main/CONTRIBUTING.md) to run local checks for Go, C#/.NET, Web/Docs, or Kotlin/Android TV. Real-world household testing reports on Jellyfin Web, Wholphin, and Google TV devices are especially valuable.
