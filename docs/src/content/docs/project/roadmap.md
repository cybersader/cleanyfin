---
title: Roadmap
description: Current delivery status across all phases, separating what is released in v0.2.0, merged on main, and still untested on a real screen.
sidebar:
  order: 1
---

:::note[Status summary]
Core implementation and automated CI are complete across Phases 0 through 5 for cooperative Jellyfin filtering, crowdsourcing, curation, mirroring, cross-rip calibration, couch marking, and automated releases. `v0.2.0` is the latest published release; newer features listed under Active Focus are merged on `main` and have not yet been tried end-to-end on a real screen at home. Server-side bypass-resistant enforcement remains on the longer-term track below.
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

Released in `v0.2.0` (with `/cleanyfin/tools` and newer refinements merged on `main`) and CI-tested across both Jellyfin `10.11` (.NET 9) and `12.4` (.NET 10):

- **Go Hub (`server/`):** Single static binary on SQLite WAL with a concurrent read pool, k-anonymity hash-prefix queries (`R08`), moderator approval, verified-voter takedown quorum, rate limits, and health probes.
- **Jellyfin Plugin (`plugin/` & `delivery/`):** Native `IMediaSegmentProvider` emitting configurable Media Segment types (default `Commercial` for Wholphin and Jellyfin Web), built-in `/cleanyfin` phone capture, `/cleanyfin/review` scene list and trimmer, `/cleanyfin/tools` editor (split out on `main`), and in-player Jellyfin Web OSD (`Shift+M` and `Shift+S`).
- **Google TV Companion (`tv-companion/`):** `Cleanyfin Quick-Mark` Android TV APK with Quick Connect sign-in, Android Keystore token encryption, focusable Quick-Mark drawer with offline QR phone handoff, and Silent Instant Mark mode.

---

## Phase 4 — Crowdsourcing, Cross-Rip Alignment, Interop & Releases (DONE)

- **Hub voting & sharing in the plugin:** Reviewers can inspect Hub segments, upvote or downvote with per-user Ed25519 keys, and publish accepted household marks directly from `/cleanyfin/tools` (in `v0.2.0`, this lived on `/cleanyfin/review`).
- **Local cross-rip auto-calibration (R04):** `SubtitleAlignment.cs` compares local subtitle cue timestamps inside the Jellyfin server to compute millisecond release offsets and submit signed metadata-only calibrations, paired with opt-in k-anonymous calibration fallback during playback lookup.
- **Portable exports:** Round-trip **MovieContentFilter `.mcf` (1.1.0)** and **Kodi/MPlayer `.edl`** export from both Jellyfin Tools (`/cleanyfin/tools`; `/cleanyfin/review` in `v0.2.0`) and the Go Hub Web UI.
- **Automated distribution:** Tag-driven GitHub Releases (`release.yml`) publish Jellyfin `10.11` and `12.4` plugin ZIPs, update `https://cybersader.github.io/cleanyfin/manifest.json`, push multi-arch `ghcr.io/cybersader/cleanyfin-api` images, build Linux `hubctl` tarballs, and sign release Android TV APKs.

---

## Phase 5 — Federation, Self-Syncing Mirrors & Curators (DONE)

- **Embedded Go Hub Web UI (`/`):** Zero-dependency browser interface with live Hub/mirror health, fingerprint lookup and `.mcf`/`.edl` export, searchable **Curator Directory** with one-click handle copying, and client-side **WebCrypto Ed25519** signing for contributor, curator, and moderator actions.
- **Subscribable curators (R09):** Verified curators can register profiles and endorse or lock segments; Jellyfin households subscribe by handle or key ID with zero-trust local precedence (`household > subscribed curator lock > subscribed curator endorsement > general approved`).
- **Turnkey mirrors & multi-mirror failover:** `docker-compose.mirror.yml` runs a self-syncing read-only mirror (`CLEANYFIN_MIRROR_SOURCE`), and Jellyfin's `ApiBaseUrl` supports up to five ordered Hub and mirror URLs for automatic read failover while keeping signed writes pinned to the primary Hub.
- **Signed Git curator bundles:** `hubctl export-bundle` and `verify-bundle` produce deterministic, timestamp-free, Ed25519-signed JSON bundles (`cleanyfin-curator-bundle-v1`) for Git-based curator distribution.

---

## Active Focus — Dogfooding & Public Database Readiness

**Published release (`v0.2.0`):** `v0.2.0` is published on GitHub Releases, GHCR (`ghcr.io/cybersader/cleanyfin-api:0.2.0`), and the Jellyfin Plugin Catalog (`https://cybersader.github.io/cleanyfin/manifest.json`).

**Merged on `main` since `v0.2.0` (unreleased; not yet tried end-to-end on a real screen):**

- **Wave A Go Hub hardening (PR #64):** Optional invite-only submissions (`CLEANYFIN_SUBMISSION_POLICY=verified`), batch segment submission (`POST /api/v1/segments/batch`, up to 200 rows per call), release-level moderation (`POST /api/v1/releases/{fingerprint}/status`), permanent DMCA/emergency takedowns (`POST /api/v1/takedowns`), moderator-only audit log (`GET /api/v1/moderation/log`), and WAL-safe SQLite backups (`hubctl backup`, using `VACUUM INTO`).
- **Rights-safe CC0 sharing, SDH guardrails, and 15-second audio preview (PR #65 & PR #70):** Explicit CC0-1.0 sharing gate that blocks `external-import` marks from leaving the household, signed batch Hub sharing in chunks of up to 100 with sequential fallback for older Hubs, SDH/homograph subtitle scan guardrails, and the provisional 15-second unstored local review audio preview (`R16`).
- **Private Movie Catalog & v2 cross-copy alignment (PR #66, PR #67, PR #68, PR #69, PR #71):** Full public catalog endpoint (`GET /api/v1/catalog` with ETag caching and opt-in signed title links), versioned v2 affine and piecewise release calibrations (`calibration_v2`), zero-second-SRT auto-align with exact runtime checks, expanded mirror sync, and live compiled C#-to-Go integration CI (`live-hub-ci.yml`).
- **Per-viewer profiles & live Web profanity muting (PR #72 & PR #73):** In-plugin per-viewer filter profiles (`/cleanyfin/profiles`, `MediaSegmentsActionFilter` on `GetItemSegments`, optional Jellyfin parental-rating fallback), live per-viewer profanity muting in Jellyfin Web (`osd.js` + `GET /Cleanyfin/marking/items/{itemId}/mutes`), and `R17` deprioritizing routine per-movie unlock requests.
- **Experimental Google TV live profanity muting prototype (PR #74):** `TvLiveMuteController` in `tv-companion/` paired with the plugin's millisecond `GET /Cleanyfin/marking/tv-clock` endpoint (`TvPlaybackClock`), required target `deviceName` filtering, **Test a 2-second mute** diagnostics, and crash-safe audio restoration.
- **Profile upgrade safety, shared-TV following, edge finder, and Review/Tools split (PR #76 through PR #84):** Defaulting parental-rating matching off on upgrade (`R18`), letting an admin-signed-in TV follow whoever is watching on that named TV (`R19`), the local and opt-in outside [edge finder](/cleanyfin/design/edge-finder/) (`R20`), splitting the mobile-friendly `/cleanyfin/review` trimmer from `/cleanyfin/tools`, and converted HLS review playback for browsers that cannot open a file directly (such as Safari with Matroska).

**Remaining unfinished work:**

- **Real-world household dogfooding:** End-to-end movie-night testing across Jellyfin `12.4`, Jellyfin Web OSD and live Web muting, per-viewer profiles across Kids/Teens/Adults accounts, Wholphin on Google TV, the signed Google TV Quick-Mark APK and its experimental live profanity muting prototype, the embedded Go Hub Web UI, and real-world evaluation of the provisional 15-second local review audio preview (R16), fixing ergonomic rough edges found in daily viewing.
- **Upgrade notes for the next release:** Tell `v0.2.0` households to update the Google TV app as well as the plugin, because the old app still saves scene marks several seconds late and only works for the account signed in to it; that `mute` marks now silence Jellyfin Web, where they did nothing before; and that Hub marks whose recorded runtime differs from the local file by more than 2 seconds stop applying after the next segment scan (R04).
- **Slow first check for TV live muting:** While nothing is playing, the Google TV companion looks for playback only every 5 seconds, so a marked word in the first few seconds after pressing play can be heard.
- **Quick-Mark menu with a real remote:** Nobody has opened the Google TV Quick-Mark menu with a remote button on a screen yet; only its code paths are tested.
- **Public database and pipeline readiness:** Remaining open items before operating a public community Hub: evaluation of local word-tightening and acoustic alignment after testing the provisional R16 boundary, public hosting with U.S. DMCA §512 agent hygiene, ClearPlay post-2015 patent freedom-to-operate check, and Jellyfin FLOSS naming check (`team@jellyfin.org`).
- **Simplified documentation:** Write shorter, plain-language setup and daily-use guides for households alongside the deeper technical docs.
- **Catalog and release polish:** Evaluate native Go cross-compilation in `server/Dockerfile` to speed up multi-arch releases and cut `v0.2.1` / `v0.3.0` once household dogfooding checks pass.

---

## Longer-Term Track — Server-Side Enforcement & Bypass Resistance

**Retained product objective.** Native Jellyfin Media Segments are cooperative and best-effort (players decide whether to skip, and original media remains accessible to clients that ignore segments). Server-side per-profile enforcement (such as pre-filtered streams or controlled delivery shelves) remains on the longer-term roadmap, gated by an explicit threat model, playback seam verification across Dolby/MKV/MP4 layouts, and acceptable operational complexity.

See [Open Questions](/cleanyfin/project/open-questions/) and [Trade-offs](/cleanyfin/project/tradeoffs/) for ongoing design considerations.
