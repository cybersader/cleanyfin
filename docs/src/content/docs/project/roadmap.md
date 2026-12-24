---
title: Roadmap
description: Current delivery status across all phases, what is shipped and CI-verified today, and what remains longer-term.
sidebar:
  order: 1
---

:::note[Status summary]
Core implementation and automated CI are complete across Phases 0 through 5 for cooperative Jellyfin filtering, crowdsourcing, curation, mirroring, cross-rip calibration, couch marking, and automated releases. Ongoing household dogfooding validates real-world player behavior, while server-side bypass-resistant enforcement remains on the longer-term track below.
:::

**North stars:** metadata-only never media (R01), super-easy self-hosting, simplify first, and build cleanly on upstream Jellyfin without forking players (R02). See [Principles](/cleanyfin/vision/principles/).

---

## Phase 0 — Research & Knowledge Base (DONE)

Completed six-dimension research (legal, prior art, Jellyfin integration, federation, tech stack, and taxonomy), recorded core architectural decisions in [Decisions](/cleanyfin/project/decisions/), and locked licensing under **AGPL-3.0-or-later** for code and **CC0-1.0** for datasets (R15).

---

## Phase 1 — Feasibility Spikes & Trust Boundaries (DONE)

Confirmed the Jellyfin Media Segments provider model (`IMediaSegmentProvider`), locked cooperative client filtering as the first-release scope while retaining server-side enforcement longer term, and established per-user Ed25519 signing (`cleanyfin-request-v1`) so API keys can never impersonate household members (`403 NotAPerson`).

---

## Phase 2 — Public Documentation Site (DONE)

Published the Astro + Starlight site under `docs/` to GitHub Pages with Playwright smoke tests in CI and automated catalog `manifest.json` updates on release.

---

## Phase 3 — End-to-End Cooperative Filtering & Household Marking (DONE)

Shipped and CI-tested across both Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10):

- **Go Hub (`server/`):** Single static binary on SQLite WAL with a concurrent read pool, k-anonymity hash-prefix queries (`R08`), moderator approval, verified-voter takedown quorum, rate limits, and health probes.
- **Jellyfin Plugin (`plugin/` & `delivery/`):** Native `IMediaSegmentProvider` emitting configurable Media Segment types (default `Commercial` for Wholphin and Jellyfin Web), built-in `/cleanyfin` phone capture and `/cleanyfin/review` editor, and in-player Jellyfin Web OSD (`Shift+M` and `Shift+S`).
- **Google TV Companion (`tv-companion/`):** `Cleanyfin Quick-Mark` Android TV APK with Quick Connect sign-in, Android Keystore token encryption, focusable Quick-Mark drawer with offline QR phone handoff, and Silent Instant Mark mode.

---

## Phase 4 — Crowdsourcing, Cross-Rip Alignment, Interop & Releases (DONE)

- **In-Review Hub voting & sharing:** Reviewers can inspect Hub segments, upvote or downvote with per-user Ed25519 keys, and publish accepted household marks directly from `/cleanyfin/review`.
- **Local cross-rip auto-calibration (R04):** `SubtitleAlignment.cs` compares local subtitle cue timestamps inside the Jellyfin server to compute millisecond release offsets and submit signed metadata-only calibrations, paired with opt-in k-anonymous calibration fallback during playback lookup.
- **Portable exports:** Round-trip **MovieContentFilter `.mcf` (1.1.0)** and **Kodi/mpv `.edl`** export from both the Jellyfin Review UI and the Go Hub Web UI.
- **Automated distribution:** Tag-driven GitHub Releases (`release.yml`) publish Jellyfin `10.11` and `12.4` plugin ZIPs, update `https://cybersader.github.io/cleanyfin/manifest.json`, push multi-arch `ghcr.io/cybersader/cleanyfin-api` images, build Linux `hubctl` tarballs, and sign release Android TV APKs.

---

## Phase 5 — Federation, Self-Syncing Mirrors & Curators (DONE)

- **Embedded Go Hub Web UI (`/`):** Zero-dependency browser interface with live Hub/mirror health, fingerprint lookup and `.mcf`/`.edl` export, searchable **Curator Directory** with one-click handle copying, and client-side **WebCrypto Ed25519** signing for contributor, curator, and moderator actions.
- **Subscribable curators (R09):** Verified curators can register profiles and endorse or lock segments; Jellyfin households subscribe by handle or key ID with zero-trust local precedence (`household > subscribed curator lock > subscribed curator endorsement > general approved`).
- **Turnkey mirrors & multi-mirror failover:** `docker-compose.mirror.yml` runs a self-syncing read-only mirror (`CLEANYFIN_MIRROR_SOURCE`), and Jellyfin's `ApiBaseUrl` supports up to five ordered Hub and mirror URLs for automatic read failover while keeping signed writes pinned to the primary Hub.
- **Signed Git curator bundles:** `hubctl export-bundle` and `verify-bundle` produce deterministic, timestamp-free, Ed25519-signed JSON bundles (`cleanyfin-curator-bundle-v1`) for Git-based curator distribution.

---

## Active Focus — Dogfooding & Public Database Readiness

`v0.2.0` is published on GitHub Releases, GHCR (`ghcr.io/cybersader/cleanyfin-api:0.2.0`), and the Jellyfin Plugin Catalog (`https://cybersader.github.io/cleanyfin/manifest.json`). Since `v0.2.0`, `main` also includes private movie catalog discovery (`GET /api/v1/catalog`, opt-in signed title links), cross-copy v2 affine/piecewise alignment with zero-second-SRT auto-align, live compiled C#-to-Go integration CI (`live-hub-ci.yml`), in-plugin per-viewer filter profiles (`/cleanyfin/profiles`, with optional Jellyfin parental-rating fallback), and live per-viewer profanity muting in Jellyfin Web (per R17, routine per-movie unlock requests are deprioritized). Remaining unfinished work:

- **Real-world household dogfooding:** End-to-end movie-night testing across Jellyfin `12.4`, Jellyfin Web OSD and live Web muting, per-viewer profiles across Kids/Teens/Adults accounts, Wholphin on Google TV, the signed Google TV Quick-Mark APK, the embedded Go Hub Web UI, and real-world evaluation of the provisional 15-second local review audio preview (R16), fixing ergonomic rough edges found in daily viewing.
- **Public database and pipeline readiness:** Remaining open items before operating a public community Hub: evaluation of local word-tightening and acoustic alignment after testing the provisional R16 boundary, public hosting with U.S. DMCA §512 agent hygiene, ClearPlay post-2015 patent freedom-to-operate check, and Jellyfin FLOSS naming check (`team@jellyfin.org`).
- **Catalog and release polish:** Keep `publish-release` artifacts isolated from repo root `assets/` before `v0.2.1` and evaluate native Go cross-compilation in `server/Dockerfile` to speed up multi-arch releases.

---

## Longer-Term Track — Server-Side Enforcement & Bypass Resistance

**Retained product objective.** Native Jellyfin Media Segments are cooperative and best-effort (players decide whether to skip, and original media remains accessible to clients that ignore segments). Server-side per-profile enforcement (such as pre-filtered streams or controlled delivery shelves) remains on the longer-term roadmap, gated by an explicit threat model, playback seam verification across Dolby/MKV/MP4 layouts, and acceptable operational complexity.

See [Open Questions](/cleanyfin/project/open-questions/) and [Trade-offs](/cleanyfin/project/tradeoffs/) for ongoing design considerations.
