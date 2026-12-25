---
title: Decisions (resolved)
description: The public decision log (R01 through R18), each with its rationale, source, and dated evolution notes.
sidebar:
  order: 6
---

> This is Cleanyfin's public architectural and product decision log (`R01` through `R18`). Each entry records the decision, its rationale, and its source. Where later implementation or owner calls refined an earlier entry, a dated evolution note appears directly beneath it. Unresolved product, legal, and longer-term enforcement calls live in [Open Questions](/cleanyfin/project/open-questions/), and active delivery work lives in [Roadmap](/cleanyfin/project/roadmap/).

:::note[Numbering note for repository contributors]
The internal repository file `.claude/41-QUESTIONS-RESOLVED.md` preserves an earlier historical delivery and playback-lab decision register (`R16` through `R27` in that file cover household plugin storage, single-reviewer workflow, non-pausing capture, and playback-lab measurement gates). That historical register uses a separate numbering sequence from public product decisions **R16** (provisional local review audio preview) and **R17** (deprioritizing routine per-movie unlock requests) recorded below.
:::

Locked 2026-07-21 (initialization research fan-out; see `knowledge-base/01-working/`):

**R01 — Metadata only, never media (the legal keystone).**
Cleanyfin distributes only timestamps, category metadata, and edit-decisions (EDL or Media Segments), applied to media the user already owns, in the user's own player. Never host, cache, transcode, proxy, export, or decrypt A/V, and never bundle clips or screenshots. *Why:* this is the exact distinction the 9th Circuit drew between ClearPlay (edit-decisions only, legal under the Family Movie Act §110(11)) and VidAngel (made copies and circumvented DRM, lost ~$62M). SponsorBlock has run this posture for years. *Source:* [legal-and-ip-landscape](/cleanyfin/research/legal/), [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) F11. *(See **R16** below for the provisional local-only 15-second review audio preview under household testing.)*

**R02 — Architecture = thin Jellyfin `IMediaSegmentProvider` plugin + small API server + companion PWA.**
Build on Jellyfin's native Media Segments (10.10+); the plugin fetches community segments from the server and emits them so native clients render skip buttons. Do not fork clients. *Why:* proven pattern (Intro Skipper, TheIntroDB, chapter-segments provider); inherits client support for free; metadata-only keeps it DMCA-safe. *Source:* [jellyfin-integration-mechanics](/cleanyfin/research/jellyfin/) R1.

**R03 — Federation v1 = SponsorBlock model (open hub + public dumps + trivial mirrors), not S2S protocols.**
One small self-hostable hub; publish the entire dataset as periodic public dumps; make read-only mirrors a first-class documented feature (sb-mirror pattern). *Why:* delivers real anti-lock-in federation and offline subsidiarity today without ActivityPub, Nostr, Matrix, or CRDT operational cost. *Source:* [federation-architecture](/cleanyfin/research/federation/) R1–R2, R6.

**R04 — Version matching = fingerprint-keyed segments + per-file offset, fail-safe on low confidence.**
Key every segment set to `(title_id + release fingerprint)` where fingerprint = OpenSubtitles moviehash + exact duration; each local file resolves to a release plus a user-adjustable `calibration_offset`. When confidence is low, prefer over-filtering or prompting rather than silently mis-timing. Chromaprint audio-anchor auto-align is opt-in v2. *Why:* wrong-rip timestamps are the #1 correctness risk and a trust-breaker for a family-safety tool. *Source:* [federation-architecture](/cleanyfin/research/federation/) F5/R3, [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/) F6/R2–R3.

**R05 — Taxonomy = fixed 9 categories × severity 0–3 + a small action enum.**
Categories (closed set for v1, free-form `tags` for the long tail): `profanity`, `sexual_dialogue`, `sex_scene`, `nudity`, `violence`, `gore`, `disturbing`, `substance_use`, `crude`. Severity `0`–`3` (none, mild, strong, extreme). Actions: `mute`, `skip`, `mark` (`blur` and `crop` are schema-reserved and rendered as `skip` in v1). *Why:* all four studied rating systems converge on 4 to 5 core categories; ordinal severity gives VidAngel-like control with 9 sliders instead of 80 toggles. A closed enum keeps federated data consistent. *Source:* [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/) R1.

**R06 — Default category→action map; profile resolves the actual action.**
Defaults: `profanity`, `sexual_dialogue`, and `crude` → `mute` (keep video and plot); `sex_scene`, `nudity`, `violence`, `gore`, and `disturbing` → `skip`; `substance_use` → `mark`. Store the default on the segment, then resolve the real action at playback from the viewer's profile. *Why:* matches ClearPlay and VidAngel behavior as well as Jellyfin's "clients decide the action" design, so one shared segment serves households with different preferences. *Source:* [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/) R4, [jellyfin-integration-mechanics](/cleanyfin/research/jellyfin/) F1.

**R07 — MVP filtering behavior = SKIP-only (Web + Android TV); EDL export for real mute (Kodi/mpv).**
Native Jellyfin clients have no mute action yet (only skip-style). Ship skip now on Web and Android TV; export EDL (action 1 = mute) for Kodi/mpv users who want true profanity mute. Be explicit that native mute is upstream-gated. *Why:* skip is the only universally working native action today; overpromising word-mute across every client would break trust. *Source:* [jellyfin-integration-mechanics](/cleanyfin/research/jellyfin/) F5/R2–R3.
*Evolution (2026-12-24):* While upstream Jellyfin Media Segments mute (feature request #3396) remains open, Cleanyfin shipped **live per-viewer profanity muting in Jellyfin Web** (PR #73, using `osd.js` and `GET /Cleanyfin/marking/items/{itemId}/mutes` to mute the HTML5 `<video>` element without skipping video) and an **experimental Google TV live profanity muting prototype** in `tv-companion/` (PR #74, using `TvLiveMuteController`, `GET /Cleanyfin/marking/tv-clock`, and Android `AudioManager`). Kodi/mpv `.edl` and `.mcf` exports remain available alongside these live muting paths.

**R08 — Account-free pseudonymous identity + moderation queue.**
Locally generated key material hashed into a public submitter ID; k-anonymity hash-prefix queries; curator-locked segments win over unlocked; no forced accounts. *Why:* matches the maintainer's cross-project dislike of account walls while giving real abuse resistance (SponsorBlock's proven recipe). *Source:* [federation-architecture](/cleanyfin/research/federation/) R4, [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) F6.
*Evolution (2026-12):* The shipped Go Hub replaced naive vote-score auto-hide with **Ed25519-signed writes** (`cleanyfin-request-v1`), **mandatory moderator approval** (`pending` submissions are never served by default until a moderator listed in `CLEANYFIN_MODERATOR_KEYS` marks them `approved`), **verified-voter takedown quorum** (`CLEANYFIN_HIDE_QUORUM` verified/moderator downvotes with more verified downvotes than upvotes to hide an approved segment), **permanent DMCA and emergency takedowns** (`POST /api/v1/takedowns`), an append-only moderation log, and optional invite-only submission policy (`CLEANYFIN_SUBMISSION_POLICY=verified`).

**R09 — Subsidiarity via subscribable curator profiles inside one open dataset.**
A household follows curators whose standards it shares; conflicting community norms coexist as competing or overlapping segment sets with a clear precedence rule (`household > subscribed curator lock > subscribed curator endorsement > general approved`), rather than requiring separate servers. *Why:* honors "different communities filter differently" without ActivityPub, using a small schema addition (curator profile, endorsements, and local subscription list). *Source:* [federation-architecture](/cleanyfin/research/federation/) R5.

**R10 — Automation is suggestion-only, human-in-the-loop.**
Subtitle plus word-list profanity detection (cleanvid/monkeyplug-style) and any AI classification write proposed suggestions only; they require explicit human confirmation before becoming active skips, mutes, or Hub submissions. *Why:* auto-seeding solves cold-start for the biggest category (Language) cheaply, but a family-safety tool cannot ship unreviewed false negatives or false positives. *Source:* [tagging-taxonomy-and-data-model](/cleanyfin/research/taxonomy/) R7.

**R11 — Interop formats are first-class: MCF (.mcf/WebVTT) + Kodi EDL, import & export.**
Support both so Cleanyfin interoperates with the existing MCF ecosystem, Kodi, PlexAutoSkip, and Stremio CleanStream. *Why:* prevents lock-in and gives households instant compatibility with other players. *Caveat:* third-party seed-data licensing (such as CC BY-NC-SA on MCF and SponsorBlock) conflicts with our CC0-1.0 dataset license (see **R15**), so external imports stay strictly local to the household and are blocked from Hub sharing (`external-import` gate). *Source:* [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) R3.

**R12 — Convention: mirror the sibling-project scaffold.**
`.claude/` numbered pointers + `knowledge-base/` temperature gradient + the Astro-Starlight `docs/` site + reproducible local dev and Playwright smoke testing. *Why:* consistency across projects and fast contributor onboarding. *Source:* maintainer instruction.

**R13 — Cooperative-first sequencing; server-side enforcement retained longer term (owner decision 2026-10-08).**
Dependable filtering on explicitly supported cooperative clients (such as Jellyfin Web and Wholphin via native Media Segments) is the first-release target. Server-side per-profile enforcement and deliberate-bypass resistance remain on the longer-term roadmap — neither abandoned nor a prerequisite for initial releases — and stay gated on a defined threat model, feasibility spike covering original-media routes and alternate clients, playback compatibility and recovery evidence, and applicable legal review. Metadata filtering or remote commands alone are never represented as unbypassable enforcement. *Source:* owner sequencing decision (2026-10-08) and [Spike A](/cleanyfin/research/spike-a-enforcement/).

**R14 — Authenticated per-user Ed25519 write path (`cleanyfin-request-v1`).**
Marking surfaces write to the Go Hub either directly or through the Jellyfin plugin's authenticated user endpoints (`POST /Cleanyfin/Segments`, `/Cleanyfin/marking/*`), signed with each Jellyfin user's own derived Ed25519 key. API keys are refused (`403 NotAPerson`), and multi-URL `ApiBaseUrl` configurations send writes strictly to the primary Hub URL while failing over reads across mirrors. *Source:* [Spike B](/cleanyfin/research/spike-b-segment-write-api/) and [Architecture](/cleanyfin/design/architecture/).

**R15 — Code and dataset licensing (locked 2026-07-21).**
Code (server, plugin, delivery libraries, TV companion, PWA, and tooling) is licensed **AGPL-3.0-or-later** (`LICENSE`). Community segment and calibration datasets are dedicated under **CC0-1.0** (`DATA-LICENSE`). Because CC BY-NC-SA sources (such as SponsorBlock and MovieContentFilter datasets) conflict with CC0, they are never ingested into the CC0 corpus without independent compatible rights. *Source:* [Legal & IP landscape](/cleanyfin/research/legal/) and [Open Questions](/cleanyfin/project/open-questions/).

**R16 — Provisional local-only review audio preview (owner decision 2026-12-23, to be tested).**
Clarifies R01 without relaxing its external or fixed-copy boundary: Cleanyfin still never uploads, hosts, caches, proxies, decrypts, or exports audio, video, thumbnails, or subtitle text to any Hub, and never creates a fixed edited copy of any film. For local household review only, the existing bounded 15-second unstored FFmpeg audio preview (`GET /Cleanyfin/marking/items/{itemId}/audio-preview`, `Cache-Control: no-store`, zero files written to disk, strictly inside the household Jellyfin server) is provisionally allowed while under real-world testing. Any broader local audio decoding (such as word-boundary tightening or local acoustic alignment) remains gated on testing and explicit owner confirmation. *Replaces:* ambiguity between literal R01 wording and the local review audio preview added in PR #65. *Source:* owner decision (2026-12-23).

**R17 — Routine per-movie temporary unlocks deprioritized (owner decision 2026-12-24).**
Per-viewer filter profiles (Kids, Teens, Adults/Unfiltered, and custom per-account rules at `/cleanyfin/profiles`) are the primary household mechanism for giving different family members different rules on the same server. Viewer-initiated "ask for a bypass" or routine temporary per-movie unlock flows are out of scope for the core experience because unlocks should be rare rather than a normal viewer workflow. *Replaces:* earlier vision framing that treated per-movie bypass requests as a routine household feature. *Source:* owner decision (2026-12-24).

**R18 — An update never weakens an account's filtering by itself (owner decision 2026-12-24).**
Every account keeps the household default, which applies every skip, until an admin picks a profile for it. Matching accounts to **Kids** or **Teens** from their Jellyfin parental rating limit is off until an admin turns it on at `/cleanyfin/profiles`, because both presets ignore milder marks. *Why:* in an upgrade test from `v0.2.0`, a teen account silently went from 7 skips to 5. *Replaces:* the automatic matching that PR #72 switched on by default. *Source:* owner decision (2026-12-24).

**R19 — A shared TV can follow whoever is watching, as a setting (owner decision 2026-12-25).**
The Google TV app has a setting for whose movies it works on: **Anyone on this TV** (the default) or **Only my account**. Following someone else needs a Jellyfin administrator sign-in and the TV's Jellyfin name, so it never acts on another room. Marks belong to the signed-in administrator, and muting always uses the watcher's own profile. *Why:* families switch Jellyfin accounts on one TV, and the remote button and word muting silently did nothing for everyone but the signed-in account. *Source:* owner decision (2026-12-25).
