---
title: Open Questions
description: Genuinely unresolved architectural, legal, and operational calls, plus a quick index of earlier questions that have since been decided.
sidebar:
  order: 5
---

:::note[Where decisions live]
Settled architectural and product decisions (`R01` through `R20`) are recorded in [Decisions (resolved)](/cleanyfin/project/decisions/), and current delivery progress lives in [Roadmap](/cleanyfin/project/roadmap/). This page tracks only the genuinely open calls that still need an owner decision, legal review, or operational proof, followed by a short reference index of earlier questions that are now resolved.
:::

## Open architectural, product, and launch questions

### Q3 (R13 longer-term track) — Server-side enforcement and bypass resistance
Owner sequencing (2026-10-08, [R13](/cleanyfin/project/decisions/)) settled cooperative filtering on supported clients as the first-release target while retaining genuine server-side enforcement and deliberate-bypass resistance on the longer-term roadmap.
- **What stays open:** Defining the formal threat and authorization boundary (alternate clients, downloads, file shares, and original-media routes), achieving clean playback seam verification across Dolby/MKV/MP4 layouts on real TV hardware, documenting failure and recovery rules, and confirming applicable legal boundaries before claiming enforcement. Metadata filtering or remote commands alone are never represented as unbypassable enforcement, and no enforceability against a server administrator or someone controlling the media is claimed.
- *Sources:* [Spike A](/cleanyfin/research/spike-a-enforcement/), [Upkeep Ledger](/cleanyfin/project/upkeep-ledger/).

### R16 boundary — Local audio decoding beyond the 15-second review preview and R20 edge finder
[R16](/cleanyfin/project/decisions/) provisionally allows the existing bounded 15-second unstored local FFmpeg review audio preview (`GET /Cleanyfin/marking/items/{itemId}/audio-preview`) while under household testing, and [R20](/cleanyfin/project/decisions/) allows bounded local unstored picture and sound decoding for the edge finder without relaxing R01's external metadata-only and no-fixed-copy rules.
- **What stays open:** Whether broader strictly local audio decoding (such as word-boundary tightening or local acoustic alignment) is worth adding after real-world dogfooding of the 15-second preview, and what explicit owner guardrails should govern it.

### Q6 — Severity ordinal ladder vs. optional boolean sub-tags
Cleanyfin ships the 9-category ordinal severity ladder (`0`–`3`, R05) so households can configure profiles with 9 sliders rather than 80 toggles.
- **What stays open:** Whether to add optional boolean sub-tags per segment (for example profanity sub-flags such as mild, strong, sexual, blasphemy, or discriminatory) for households that want finer distinctions without breaking the default slider UX.
- *Sources:* [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/).

### Q7 — Cross-cut verification limits
`main` includes exact OpenSubtitles moviehash lookup (released in `v0.2.0`), plus Private Movie Catalog candidate discovery (`GET /api/v1/catalog`), v1 fixed-offset and v2 affine/piecewise calibrations, and zero-second-SRT auto-align (merged on `main`), all gated on exact duration checks and human review (R04).
- **What stays open:** Whether any automated cross-cut verification beyond human-confirmed calibrations is safe for genuinely re-edited cuts (theatrical vs. extended vs. TV edits), where silently applying the wrong cut's timings would break household trust. Until proven safe, distinct cuts remain distinct releases and uncertain bindings fail closed.
- *Sources:* [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/), [federation-architecture](/cleanyfin/research/federation/).

### Q8 — Jellyfin and "-fin" trademark and naming check
"Cleanyfin" builds on the Jellyfin ecosystem and the community "-fin" naming convention.
- **Current lean:** Proactively email `team@jellyfin.org` for an official FLOSS naming acknowledgment before wider public promotion or community Hub launch; otherwise rely on Jellyfin's general third-party allowance.
- *Sources:* [legal-and-ip-landscape](/cleanyfin/research/legal/).

### S8 — Lightweight ClearPlay post-2015 patent freedom-to-operate check
*Corrected 2026-12-31:* the three patents this page used to name are not the open risk. On Google Patents, [US9762963](https://patents.google.com/patent/US9762963B2/en) and [US10313744](https://patents.google.com/patent/US10313744B2/en) are listed as expired, and [US11750887](https://patents.google.com/patent/US11750887B2/en) belongs to Black Wave Adventures LLC, not ClearPlay, and covers placing advertisements. Other ClearPlay patents are still listed as active, so this is not a clearance. Google Patents calls its status and owner entries assumptions, so the USPTO records decide.
- **Current lean:** Run a focused, low-cost freedom-to-operate review that starts from ClearPlay's whole portfolio instead of those three, before any funded promotion, donations, or large-scale public campaign.
- *Sources:* [legal-and-ip-landscape](/cleanyfin/research/legal/).

### S10 — Cross-border legal guidance
The U.S. Family Movie Act (17 U.S.C. §110(11)) has no direct statutory equivalent in the EU or UK.
- **Current lean:** Keep Hub and mirror nodes independently operated so no single operator aggregates global liability, and publish clear per-jurisdiction operator guidance before public Hub launch.
- *Sources:* [legal-and-ip-landscape](/cleanyfin/research/legal/).

### Public Hub operations — DMCA §512 agent, key governance, and recovery cadence
Before operating a public community Hub (as opposed to private household or small-group self-hosting), several operational policies still need owner sign-off:
- **DMCA §512 agent setup:** Registering a designated DMCA agent and publishing a clear takedown intake path backed by the permanent takedown endpoint merged on `main` (`POST /api/v1/takedowns`).
- **Key rotation, revocation, and trust reset:** Operational runbook for rotating compromised `CLEANYFIN_MODERATOR_KEYS`, revoking or retiring a curator handle, and handling legacy-key transitions.
- **Backup verification and recovery targets:** Defining an off-device restore cadence and recovery-point target around `hubctl backup` (SQLite `VACUUM INTO` snapshots plus coordinated keys/config) and setting a sustainable weekly maintainer budget.

---

## Resolved questions (historical reference)

These earlier design questions from the July 2026 planning snapshot have been decided and implemented:

| # | Question | Resolution | Where documented |
|---|---|---|---|
| **Q1** | Primary server language (Go vs. .NET vs. Node/TS) | **Go** (single static binary with `go:embed` Web UI and pure-Go `modernc.org/sqlite`). | [Architecture](/cleanyfin/design/architecture/) |
| **Q2** | Dataset and code licenses | **CC0-1.0** for the dataset (`DATA-LICENSE`) and **AGPL-3.0-or-later** for code (`LICENSE`); CC BY-NC-SA sources are never ingested into the CC0 corpus. | [R15](/cleanyfin/project/decisions/) |
| **Q4** | Jellyfin 10.11+ segment write API | Core Jellyfin has no segment write endpoint; Cleanyfin hosts its own authenticated plugin routes (`POST /Cleanyfin/Segments`, `/Cleanyfin/marking/*`) backed by per-user Ed25519 Hub writes (`cleanyfin-request-v1`). | [R14](/cleanyfin/project/decisions/), [Spike B](/cleanyfin/research/spike-b-segment-write-api/) |
| **Q5** | Overload Jellyfin's enum vs. external taxonomy | Carry Cleanyfin's 9-category taxonomy in Cleanyfin's own stores and translate at emit time (default `Commercial` on Jellyfin; per-viewer filtering via `MediaSegmentsActionFilter`). | [R05](/cleanyfin/project/decisions/), [Data Model](/cleanyfin/design/data-model/) |
| **S1** | Do read-only mirrors accept upstream submissions? | No. Mirrors remain read-only (`CLEANYFIN_READ_ONLY=true`) and sync atomically from upstream; writes stay pinned to the primary Hub, and curators can also distribute deterministic Ed25519-signed Git bundles via `hubctl`. | [R03](/cleanyfin/project/decisions/), [Contribution Workflows](/cleanyfin/design/contribution-workflows/) |
| **S2** | Account-free abuse and publication controls | Ed25519-signed writes, mandatory moderator approval (pending rows never served publicly by default), verified-voter takedown quorum (`CLEANYFIN_HIDE_QUORUM`), per-IP/per-key rate limits, permanent takedowns, and optional `CLEANYFIN_SUBMISSION_POLICY=verified`. | [R08](/cleanyfin/project/decisions/), [Contribution Workflows](/cleanyfin/design/contribution-workflows/) |
| **S3** | Backup mechanism for SQLite | Consistent WAL-safe snapshots via `hubctl backup` (`VACUUM INTO`, verified with `PRAGMA integrity_check`; never raw-copying an active DB file), with optional Litestream replication for off-box durability. | [Architecture](/cleanyfin/design/architecture/) |
| **S4** | Supported Jellyfin ABI targets | Both **Jellyfin `10.11` (`net9.0`)** and **Jellyfin `12.4` (`net10.0`)** build, pass CI, and publish in the automated release catalog. | [Upkeep Ledger](/cleanyfin/project/upkeep-ledger/) |
| **S5** | Marking UI architecture | Built-in zero-dependency plugin pages on Jellyfin's own origin (`/cleanyfin`, `/cleanyfin/review`, `/cleanyfin/profiles`, `/cleanyfin/tools`), embedded Go Hub Web UI at `/`, and optional standalone Vite + TypeScript `pwa/`. | [Architecture](/cleanyfin/design/architecture/) |
| **S6** | Auto-mute aggressiveness for subtitle scans | Whole-cue suggestion-only scan with SDH and homograph guardrails; humans review and tighten boundaries in `/cleanyfin/tools` or `/cleanyfin/review` before publishing. | [R10](/cleanyfin/project/decisions/), [Contribution Workflows](/cleanyfin/design/contribution-workflows/) |
| **S7** | DRM-protected commercial streams | Permanently out of scope; Cleanyfin operates strictly on user-owned Jellyfin library media. | [R01](/cleanyfin/project/decisions/), [Vision](/cleanyfin/vision/vision/) |
| **S9** | Player-specific exports vs. writable library mount | Serve segments via Jellyfin's API by default and offer on-demand `.mcf` (1.1.0) and Kodi/MPlayer `.edl` downloads from `/cleanyfin/tools` (previously Review in `v0.2.0`) and the Hub Web UI without requiring a writable media mount. | [R11](/cleanyfin/project/decisions/), [Data Model](/cleanyfin/design/data-model/) |

See also: [Trade-offs](/cleanyfin/project/tradeoffs/) (accepted tensions) and [Contribution Workflows](/cleanyfin/design/contribution-workflows/).
