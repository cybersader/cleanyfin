---
title: Vision
description: The elevator pitch, what success looks like for households, and the longer arc from a single self-hosted node to curator-signed federation and longer-term enforcement.
sidebar:
  order: 2
---

## The elevator pitch

Cleanyfin is an open-source, self-hosted **content-filtering layer for Jellyfin**, backed by a **federated, crowdsourced database of tagged segments**. It brings the ClearPlay and VidAngel experience (skipping and muting profanity, violence, and nudity per viewer profile) onto a SponsorBlock-style open data model (community-submitted, moderated, mirrorable timestamps under CC0-1.0).

It is **DMCA-safe by construction**: Hubs distribute **only** timestamps, category metadata, and edit-decisions applied in real time to media the user already owns, inside the user's own player. Cleanyfin never hosts, caches, proxies, or decrypts A/V on a Hub and never creates a fixed edited copy of any film, staying strictly on the ClearPlay side of the Family Movie Act boundary (R01). Local review may decode bounded unstored audio previews ([R16](/cleanyfin/project/decisions/)) and local camera cuts ([R20](/cleanyfin/project/decisions/)) inside the household server; sending scene stills to an outside vision model is blocked by default (**Never**) unless an administrator opts in under [R20](/cleanyfin/project/decisions/) ([legal research](/cleanyfin/research/legal/)).

Category word: **"layer/filter."** Not a VidAngel clone, and not a separate media server.

## What success looks like

A Jellyfin household admin should be able to:

1. **Install one plugin** from the Jellyfin catalog manifest (`https://cybersader.github.io/cleanyfin/manifest.json`) and optionally run **one `docker compose up`** to stand up a self-hosted Go Hub with its embedded Web UI. A non-expert is running in minutes, and writable Hub backups are a single `hubctl backup` command (R02; [Architecture](/cleanyfin/design/architecture/)).
2. **Give every family member their own filter rules:** Assign **Kids**, **Teens**, **Adults / Unfiltered**, or custom per-category severity thresholds per Jellyfin account at `/cleanyfin/profiles` (with optional fallback to Jellyfin's parental-rating limits). Routine viewer-initiated per-movie unlock requests stay out of the core flow because profiles handle day-to-day household differences cleanly (R05, R06, R17).
3. **Mark scenes effortlessly from the couch:** Stamp moments from Jellyfin Web (`Shift+M` / `Shift+S`), a phone shortcut (`/cleanyfin`), or a spare remote button on Google TV, then trim and approve them in `/cleanyfin/review` and share rights-clear CC0 marks from `/cleanyfin/tools` using pseudonymous Ed25519 keys with no account wall (R08, R10, R15; [Contribution Workflows](/cleanyfin/design/contribution-workflows/)).
4. **Watch the community database grow and mirror freely:** Stand up a self-syncing read-only mirror with one Compose file, configure multi-mirror failover in Jellyfin, subscribe to trusted curators, and verify deterministic signed Git curator bundles (R03, R09; [federation research](/cleanyfin/research/federation/)).

### Honest scope today

- **Cooperative filtering first; server-side enforcement longer term (R13):** Native Jellyfin Media Segments skips (default `Commercial`, released in `v0.2.0`), live per-viewer Jellyfin Web profanity muting (`osd.js`), and the experimental Google TV live profanity muting prototype (`TvLiveMuteController`) all work cooperatively without forking Jellyfin or Wholphin. Per-viewer profiles and live Web/TV muting are merged on `main` and have not yet been tried end-to-end on a real screen at home. Genuine bypass-resistant server-side enforcement remains a separately gated longer-term roadmap track.
- **Native upstream mute is still open (R07):** Jellyfin's own Media Segments API still has no native mute action (upstream request #3396). Live Web muting, experimental Google TV muting, and `.edl`/`.mcf` exports fill the gap today without silently converting mutes into skips.
- **Fail-safe version matching (R04):** Segments key to `(moviehash + exact duration)`, bridged across rips by Private Movie Catalog local discovery and approved v1/v2 calibrations. When no verified match exists, Cleanyfin applies no community segments rather than silently mis-timing a family filter.

## The longer arc

The goal is keeping the **openness promise credible without heavy distributed-systems machinery**. Each stage adds a real property without forcing a rewrite of earlier layers:

```text
Stage 1  Single self-host node   (v0.2.0 + main) one compose file; SQLite WAL released; hubctl backup, per-viewer profiles, and Web/TV live muting merged on main (untested on a real screen)
Stage 2  Mirror network          (v0.2.0)        public dumps + turnkey self-syncing read-only mirrors + 5-URL failover
Stage 3  Curator federation      (v0.2.0)        subscribable curators, local lock precedence, and Ed25519-signed Git bundles (hubctl)
Stage 4  Cross-rip alignment     (v0.2.0 + main) v1 offset calibration released; Private Movie Catalog + v2 affine/piecewise calibrations + zero-2nd-SRT auto-align merged on main
Stage 5  Broader interop         (v0.2.0 + main) .mcf 1.1.0 and Kodi/MPlayer .edl export released; rights-safe CC0 sharing gate merged on main
Stage 6  Native mute & hardening (ONGOING)       real-screen dogfooding, upstream Jellyfin mute (#3396), R16 audio-preview evaluation, public Hub §512 readiness, longer-term R13 enforcement
```

## Explicitly OUT of scope (permanent non-goals)

| Non-goal | Why |
|---|---|
| **Hosting, caching, transcoding, or exporting media** | The legal keystone (R01). Metadata only over every network, and never a fixed edited copy of any film. *(The provisional R16 local review audio preview stays strictly inside the household server, unstored, and capped at 15 seconds while under evaluation.)* *(The approved exceptions for pictures are the opt-in edge finder under [R20](/cleanyfin/project/decisions/), which is set to **Never** by default, and the unstored local stills the review pages show while a video loads under [R16](/cleanyfin/project/decisions/).)* |
| **DRM circumvention** (rip-your-disc helpers or decrypting streams) | DMCA §1201 carries strict liability independent of infringement. Cleanyfin never touches a technological protection measure (R01). |
| **Hyperscalers or Kubernetes** | Self-hosting is the mission. Single-node resilience via `restart: unless-stopped`, `/healthz`, and `hubctl backup` or Litestream keeps setup accessible. |
| **Forced accounts** | Contribution safety comes from local Ed25519 signing keys, moderator approval, verified-voter takedown quorum, and curator locks rather than an email/password wall (R08). |
| **Forking Jellyfin or its clients** | Build cleanly on native Media Segments, in-memory Web overlays, and lightweight companion surfaces; contribute upstream instead (R02). |
| **Heavy S2S protocols** (ActivityPub, Nostr, Matrix, or shared-DB CRDTs) | Public dumps, self-syncing mirrors, and signed Git curator bundles deliver real subsidiarity at a fraction of the operational cost (R03). |
| **Filtering commercial DRM streams** | Operating strictly on the household's own Jellyfin library files keeps the legal and technical scope clean (R01). |
| **Routine per-movie unlock requests** | Per-viewer filter profiles handle different family standards cleanly without turning unlocks into an everyday viewer habit (R17). |

Reality checks: the U.S. Family Movie Act safe harbor is **U.S.-only** (no EU or UK statutory equivalent), so independent node operators bear their own local legal responsibility, and a targeted **freedom-to-operate review** of ClearPlay's post-2015 patents belongs before any funded launch (see [legal research](/cleanyfin/research/legal/) and [Open Questions](/cleanyfin/project/open-questions/)).

Next: install or self-host in five minutes via [Start here](/cleanyfin/start-here/), or check what is shipped and what is next on the [Roadmap](/cleanyfin/project/roadmap/).
