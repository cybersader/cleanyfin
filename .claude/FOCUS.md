# cleanyfin — Current Focus

> Canonical unfinished-work list: **"Active Focus"** in [`docs/src/content/docs/project/roadmap.md`](../docs/src/content/docs/project/roadmap.md). Keep unfinished work there so there is only one active task list to maintain.

## Current status (`v0.2.0`)

Cleanyfin `v0.2.0` is released across all four stacks and verified in CI:

- **Go Hub & CLI (`server/`):** SQLite WAL with concurrent read pool, k-anonymity hash-prefix queries (R08), Ed25519-signed writes, moderator approval with verified-voter takedown quorum, embedded Web UI and Curator Directory at `/`, turnkey self-syncing read-only mirrors (`docker-compose.mirror.yml`), and deterministic Ed25519-signed Git curator bundles (`hubctl export-bundle` / `verify-bundle`).
- **C# Jellyfin Plugin (`plugin/`, `delivery/`):** Dual-target Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10), `IMediaSegmentProvider` with up to 5 failover Hub/mirror URLs, opt-in R04 cross-rip calibration fallback, R09 curator lock precedence, in-player Web OSD (`Shift+M` / `Shift+S`), built-in `/cleanyfin` capture and `/cleanyfin/review` editor with content-hash cache busting, local subtitle-cue timing comparison, signed in-Review Hub voting/sharing, and `.mcf` 1.1.0 / `.edl` exports.
- **Google TV / Android TV Companion (`tv-companion/`):** Signed release APK (`cleanyfin-quick-mark-0.2.0.apk`) with Jellyfin Quick Connect, Android Keystore (AES-256-GCM) token storage, minimal Accessibility key listener, focusable Quick-Mark drawer with offline QR phone handoff, and Silent Instant Mark mode.
- **Automated Releases & Catalog:** Tag-driven `.github/workflows/release.yml` publishing Jellyfin `10.11` and `12.4` ZIPs, `https://cybersader.github.io/cleanyfin/manifest.json`, multi-arch `ghcr.io/cybersader/cleanyfin-api` images, `hubctl` tarballs, and signed APKs.

## Settled owner decisions (canonical record: `docs/src/content/docs/project/decisions.md`)

- **Metadata-only legal boundary (R01):** Never distribute, host, cache, transcode, or decrypt copyrighted A/V or DRM.
- **Cooperative-first sequencing with server-side enforcement retained longer term (R13, owner decision 2026-10-08):** Dependable filtering on explicitly supported cooperative clients (Jellyfin Web, Wholphin, and other Media Segments players) is the initial release target. Server-side per-profile enforcement and bypass resistance remain on the longer-term roadmap, gated on a defined threat model, feasibility spike, playback compatibility evidence, and applicable legal review.
- **Licensing (R15):** Code is `AGPL-3.0-or-later` (`LICENSE`); community dataset is `CC0-1.0` (`DATA-LICENSE`), with no `CC BY-NC-SA` ingest into the CC0 corpus.

## Where to read next

- **New agent entry point:** [`AGENTS.md`](../AGENTS.md) and [`docs/src/content/docs/start-here.md`](../docs/src/content/docs/start-here.md)
- **Unfinished work & longer-term roadmap:** [`docs/src/content/docs/project/roadmap.md`](../docs/src/content/docs/project/roadmap.md)
- **Decisions & open questions:** [`docs/src/content/docs/project/decisions.md`](../docs/src/content/docs/project/decisions.md) and [`docs/src/content/docs/project/open-questions.md`](../docs/src/content/docs/project/open-questions.md)
- **Four-stack build and CI checks:** [`CONTRIBUTING.md`](../CONTRIBUTING.md)
