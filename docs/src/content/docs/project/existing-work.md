---
title: Existing Work & cleanyfin's Opening
description: The one direct competitor, the real standard behind it, and the four-way gap Cleanyfin closes.
sidebar:
  order: 3
---

> Backed by the deep-dive [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/). This page explains why Cleanyfin exists: the direct Jellyfin competitor, the MCF standard behind it, and the four-way combination no other open-source project shipped together. For the full parts bin, see [Prior Art](/cleanyfin/project/prior-art/).

## The direct competitor

**`jacob-willden/jellyfin-plugin-moviecontentfilter`** was the only Jellyfin-specific content-filter plugin when Cleanyfin began.

- Small single-developer repository (~17 stars, ~15 commits, GPL-3.0, C# and HTML).
- Self-described as early work-in-progress with no published releases.
- Built on the VideoSkip browser extension and Intro Skipper with choice-based skip/mute (the same metadata-only posture Cleanyfin requires under R01).
- Consumes **local `.mcf` files**, shipping no crowdsourced database, no moderation, no federation or mirrors, no per-viewer profiles, and no in-player marking.

It chose the right metadata-only posture without building the surrounding crowdsourcing, curation, profile, and marking system.

## The standard behind it — interoperate, don't dismiss

**`delight-im/MovieContentFilter` (MCF)** is the real prior-art standard: an AGPL-3.0 open `.mcf`/WebVTT filter format, a content taxonomy (violence, sex/nudity, profanity, drugs across low/medium/high with skip or mute), and a crowdsourced filter site (`moviecontentfilter.com`, filters licensed **CC BY-NC-SA 4.0**).

Cleanyfin treats `.mcf` as a **first-class local import/export interop format** (R11) rather than a rival to replace. Because MCF's crowdsourced filters are licensed CC BY-NC-SA 4.0 and Cleanyfin's public dataset is dedicated under **CC0-1.0** (R15), Cleanyfin never bulk-ingests CC BY-NC-SA datasets into the Hub and enforces an explicit `external-import` gate that keeps imported third-party `.mcf` files strictly local to the household.

## Cleanyfin's opening — the four things, together

No earlier open-source project offered all four pillars together:

| # | Capability | Who had a piece | Who ships all four |
|---|---|---|---|
| 1 | **Crowdsourcing and moderation** (Ed25519 signing, moderator approval, verified-voter quorum, no account wall) | SponsorBlock (YouTube), CleanStream (Stremio), MCF site | — |
| 2 | **Federation and self-hosting** (offline household mode, public dumps, turnkey read-only mirrors, subscribable curators, signed Git bundles) | SponsorBlock dumps; nobody in the Jellyfin space | — |
| 3 | **Per-viewer Jellyfin filtering** (`/cleanyfin/profiles` with `MediaSegmentsActionFilter`, live Web muting, experimental TV muting; cooperative first per R13, routine unlocks deprioritized per R17) | `jellyfin-plugin-moviecontentfilter` (no per-profile rules); TheIntroDB (intros only) | — |
| 4 | **Frictionless couch marking** (Jellyfin Web OSD, `/cleanyfin` phone shortcut, Google TV Quick-Mark companion, `/cleanyfin/review`) | `segment-editor` (not wired to a crowdsourced Hub) | — |
| — | **All four in one system** | | **Cleanyfin** |

Each capability existed in isolation (see [Prior Art](/cleanyfin/project/prior-art/)). Cleanyfin combines SponsorBlock's open crowdsourcing and mirror model, Jellyfin's native Media Segments and per-viewer profile filtering, couch-friendly marking across Web/phone/TV, and `.mcf`/`.edl` interop on a single self-hostable stack (R02, R03, R06, R08, R09, R11, R15).

## Honest caveats

- **Native mute gap (R07):** Upstream Jellyfin Media Segments still has no native mute action (feature request [#3396](https://features.jellyfin.org/posts/3396/api-support-for-muting-media-for-content-filtering-plugin-support)). On `main` (unreleased and not yet tried end-to-end on a real screen), Cleanyfin adds **live per-viewer profanity muting in Jellyfin Web** and an **experimental Google TV muting prototype**, alongside Kodi/MPlayer `.edl` and `.mcf` exports (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`), while keeping native skips honest.
- **Cooperative first, enforcement longer term (R13):** Per-viewer profile filtering is merged on `main` for cooperative Jellyfin clients (unreleased and not yet tried on a real screen); genuine bypass-resistant server-side enforcement remains a separately gated longer-term track on the [Roadmap](/cleanyfin/project/roadmap/).
- **Pragmatic federation (R03, R09):** Instead of heavy S2S protocols, Cleanyfin provides public dumps, turnkey self-syncing read-only mirrors, multi-mirror failover, and deterministic Ed25519-signed Git curator bundles (`hubctl`).

## Sources

Direct-competitor and MCF detail, plus the SponsorBlock, TheIntroDB, and segment-editor comparisons, are cited in [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) (findings F1, F2, F4, F5, F6; recommendation R6).
