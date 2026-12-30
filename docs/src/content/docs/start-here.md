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
   - **Household-only:** Clear **cleanyfin hub URLs (optional)** in Cleanyfin plugin settings (it defaults to `http://localhost:8080`). Marks stay strictly on your Jellyfin server.
   - **Self-hosted Hub:** Run `docker compose up -d --build` from the repo root (or pull the multi-arch `ghcr.io/cybersader/cleanyfin-api` image) to start a Hub with its embedded 3-tab Web UI (**Overview and Lookup**, **Curators**, and **Console**), `.mcf`/`.edl` exporter, and browser WebCrypto signing console at `/`.
   - **Turnkey read-only mirror:** Point `docker-compose.mirror.yml` at any upstream Hub with `CLEANYFIN_MIRROR_SOURCE=https://upstream.example.org`, then list up to five comma-separated Hub and mirror URLs in Jellyfin plugin settings for automatic read failover.
3. **Configure per-viewer filter profiles (on `main`):**
   - Open `/cleanyfin/profiles` on your Jellyfin server to assign **Kids**, **Teens**, **Adults / Unfiltered**, or custom per-category severity thresholds per Jellyfin account (with optional fallback to Jellyfin's built-in parental-rating limits).
4. **Mark, review, and align scenes:**
   - **Jellyfin Web:** Click the Cleanyfin control in the video player bar, or press `Shift+M` (mark now) and `Shift+S` (start/end scene span). On `main`, the same in-memory Web overlay also performs live per-viewer profanity muting during playback.
   - **Phone and computer:** Scan the QR code in Jellyfin's Cleanyfin settings to open `/cleanyfin` for 1-tap marking, or open `/cleanyfin/review` to trim, approve and turn on the scenes you marked. `/cleanyfin/tools` has the rest: exact frame controls, subtitle-scan suggestions (with a provisional 15-second local audio preview on `main`), discover matching rips locally via the Private Movie Catalog, compute v1 or v2 cross-copy calibrations, vote on community segments, share rights-clear CC0 marks in signed batches, and export `.mcf` or `.edl` files.
   - **Android TV / Google TV:** Sideload the **Cleanyfin Quick-Mark** APK from GitHub Releases to bind a spare remote key to an on-screen Quick-Mark menu (with offline QR phone handoff) or silent instant mark. On `main`, the companion also includes an experimental **Mute words on this TV** prototype with a built-in **Test a 2-second mute** check.

## Release and branch status

### Published release (`v0.2.0`)

- **Go Hub (`server/`):** SQLite WAL database with a concurrent read pool, 5-character k-anonymity hash-prefix queries (`R08`), Ed25519-signed writes, moderator approval with verified-voter takedown quorum, embedded Web UI at `/`, self-syncing mirror mode, and deterministic signed Git curator bundles via `hubctl`.
- **C# Jellyfin Plugin (`plugin/` and `delivery/`):** Native `IMediaSegmentProvider` on Jellyfin `10.11` and `12.4`, multi-mirror read failover, opt-in R04 cross-rip calibration fallback, R09 curator lock precedence, in-player Web OSD injection, local subtitle-cue timing alignment, and signed in-Review Hub voting and sharing.
- **Google TV Companion (`tv-companion/`):** Quick Connect login with Android Keystore token storage, minimal `AccessibilityService` key listener, focusable Quick-Mark drawer with offline QR code, and 3-minute per-user phone handoff.

### Merged on `main` (unreleased; not yet tried end-to-end on a real screen)

- **Per-viewer profiles and live profanity muting:** In-plugin `/cleanyfin/profiles` UI with `MediaSegmentsActionFilter` per-viewer segment filtering, live per-viewer profanity muting in Jellyfin Web (`osd.js` + `/mutes`), and an experimental Google TV live profanity muting prototype (`TvLiveMuteController` + `/tv-clock`).
- **Private Movie Catalog and v2 cross-copy alignment:** ETag-cached `GET /api/v1/catalog` for strictly local movie discovery inside Jellyfin, opt-in signed title linking, versioned v2 affine and piecewise calibrations, and zero-second-SRT auto-align with exact runtime checks.
- **Rights-safe CC0 batch sharing and rapid triage:** Explicit CC0-1.0 sharing gate excluding `external-import` marks, signed batch Hub sharing (up to 100 per call with sequential fallback), SDH/homograph scan guardrails, and the provisional 15-second unstored local review audio preview (`R16`).
- **Wave A Hub hardening:** Optional `CLEANYFIN_SUBMISSION_POLICY=verified`, release-level moderation, permanent DMCA/emergency takedowns (`POST /api/v1/takedowns`), moderator-only audit log (`GET /api/v1/moderation/log`), and SQLite WAL backups via `hubctl backup` (`VACUUM INTO`).

Native Jellyfin Media Segments skips and live Web/TV profanity muting are best-effort cooperative client paths. Server-side bypass-resistant enforcement remains on the longer-term [roadmap](/cleanyfin/project/roadmap/).

## Where to read next

| If you want to learn about | Read |
| --- | --- |
| The four-stack architecture, profiles, and failover | [Architecture](/cleanyfin/design/architecture/) |
| Marking, review, cross-rip calibration, voting, and curators | [Contribution Workflows](/cleanyfin/design/contribution-workflows/) |
| Google TV remote quick-mark, live muting, and platform matrix | [On-TV Quick-Mark & Phone Handoff](/cleanyfin/design/tv-quick-mark/) |
| Segment schema, 11 SQLite tables, and fingerprint keying | [Data Model](/cleanyfin/design/data-model/) |
| The why and the Family Movie Act legal line | [The Problem](/cleanyfin/vision/problem/) and [Legal deep-dive](/cleanyfin/research/legal/) |
| Roadmap, decisions, and open questions | [Roadmap](/cleanyfin/project/roadmap/), [Decisions](/cleanyfin/project/decisions/), and [Open Questions](/cleanyfin/project/open-questions/) |

## How to help

Read the [Contributor Guide](https://github.com/cybersader/cleanyfin/blob/main/CONTRIBUTING.md) to run local checks for Go, C#/.NET, Web/Docs, or Kotlin/Android TV. Real-world household testing reports on Jellyfin Web, Wholphin, and Google TV devices are especially valuable.
