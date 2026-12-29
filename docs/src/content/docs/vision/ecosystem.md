---
title: The Ecosystem
description: The who's-who of content filtering and crowdsourced timestamps, and the exact four-way gap where cleanyfin fits.
sidebar:
  order: 4
---

Cleanyfin is not inventing a brand-new category; it assembles proven pieces that previously existed only *separately*. This is the landscape map of who does what and where Cleanyfin fits. Deeper notes live in [prior-art](/cleanyfin/research/prior-art-oss/), [Jellyfin integration](/cleanyfin/research/jellyfin/), [Prior Art](/cleanyfin/project/prior-art/), and [Existing Work](/cleanyfin/project/existing-work/).

## The two load-bearing foundations

- **Jellyfin — the host we build on (without forking).** Native **Media Segments** landed in server 10.10 and matured across 10.11 and 12.4. The shipped `MediaSegmentDto` carries only `Id`, `ItemId`, `Type`, `StartTicks`, and `EndTicks` (there is no `Action`, `StreamIndex`, or `Comment` field on Jellyfin's DTO, R14). Plugins supply segments via `IMediaSegmentProvider`, and clients render the skip UI. Cleanyfin registers as a standard segment provider (R02) and designs around three structural facts: (1) Jellyfin's **type enum is fixed** (Intro, Outro, Recap, Preview, Commercial, and Unknown), so Cleanyfin keeps its 9-category taxonomy in its own stores and translates `skip` spans to `Commercial` (configurable) at emit time; (2) **no native Media Segments mute action exists yet** (upstream request #3396), so on `main` (unreleased and not yet tried end-to-end on a real screen) Cleanyfin pairs native skips with **live per-viewer Jellyfin Web profanity muting** (`osd.js`), an **experimental Google TV live muting prototype** (`TvLiveMuteController`), and `.edl` (Kodi/MPlayer) and `.mcf` exports (R07); and (3) Jellyfin's provider pipeline is **global per item**, so on `main` Cleanyfin adds `MediaSegmentsActionFilter` and `/cleanyfin/profiles` for per-viewer cooperative filtering while keeping server-side bypass-resistant enforcement on the longer-term roadmap (R13).
- **SponsorBlock — the data model we adapt.** SponsorBlock proved the architecture for crowdsourced timestamps: community submission, voting, moderation overrides, **public downloadable database dumps**, and **hash-prefix privacy queries**. Cleanyfin adapts those mechanics for movies and TV keyed by release fingerprint (R03, R08), strengthening them with Ed25519 signing keys, mandatory moderator approval, and verified-voter takedown quorum. SponsorBlock's dataset is licensed **CC BY-NC-SA 4.0**, so Cleanyfin chose **CC0-1.0** for its dataset and **AGPL-3.0-or-later** for its code (R15) and never ingests CC BY-NC-SA data into its CC0 corpus.

## Product reference points (the feature bar)

| Product | What it is | Take-away for Cleanyfin |
|---|---|---|
| **ClearPlay** | Commercial edit list applied in the user's own player; ~14 categories; 20+ years legal | The Family Movie Act architecture Cleanyfin emulates and the curated-catalog bar |
| **VidAngel** | Commercial streaming filter over Netflix, Prime, and similar services | Cautionary legal lesson (DRM decryption and fixed copies lost in court); word-level mute is the UX standard |
| **TVGuardian** | Hardware and closed-caption audio filter with a 150+ word dictionary | Inspiration for clean sentence- and word-level profanity muting |

## Where we fit — the landscape map

```text
              CROWDSOURCED DATA MODEL  ───────────────►
              (submit / vote / moderate / public dump)
        low                                         high
   ┌───────────────────────────┬──────────────────────────────┐
 J │  jacob-willden MCF plugin  │        ✦ cleanyfin ✦          │  Jellyfin-
 E │  (early, local .mcf,       │  (crowdsourced + federated +  │  native
 L │   no crowdsourcing)        │   per-profile + couch mark)   │
 L ├───────────────────────────┼──────────────────────────────┤
 Y │  TheIntroDB (intros only)  │  SponsorBlock (YouTube ads,   │  adjacent /
 F │  Intro Skipper (auto-detect)│  not content-filtering)      │  other host
 I └───────────────────────────┴──────────────────────────────┘
   Adjacent hosts: Kodi + EDL, Plex + PlexAutoSkip, and Stremio CleanStream
```

## Adjacent and interop players

- **Kodi + EDL:** The oldest, simplest portable edit-decision format (`start end action`, where 0 is cut and 1 is mute). 3-column `.edl` export is a first-class interop target for Kodi and MPlayer users (R11); mpv uses its own `# mpv EDL v0` format rather than 3-column Kodi/MPlayer `.edl`.
- **Plex + PlexAutoSkip:** Closest Plex analog (server-side Python skipping and muting), but in maintenance mode with no shared database. Shows the ceiling of single-instance tools.
- **Movie Content Filter (MCF):** Open `.mcf`/WebVTT standard and taxonomy (`delight-im`) plus its CC BY-NC-SA crowdsourced site. Cleanyfin treats `.mcf` as a first-class local import/export interop format (R11) while blocking third-party imports (`external-import`) from entering the CC0 Hub corpus (R15).
- **Stremio CleanStream:** MCF-compatible crowdsourced Stremio addon validating community content filtering on another host.
- **cleanvid and monkeyplug:** Subtitle- and speech-based profanity detection emitting edit decisions; inspiration for Cleanyfin's suggestion-only subtitle scanner (R10).
- **Intro Skipper and segment-editor:** Key references for Jellyfin's `IMediaSegmentProvider` contract and in-player timestamp marking workflows.

## Where Cleanyfin sits (the gap)

Every earlier open-source project covered only part of the picture, and none combined all four pillars: (1) crowdsourced moderation with Ed25519 keys, (2) self-hosted federation with turnkey mirrors and signed curator bundles, (3) per-viewer Jellyfin filtering (cooperative today per R13 with routine per-movie unlocks deprioritized per R17, and server-side enforcement on the longer-term roadmap), and (4) frictionless couch marking across Web, phone, and Google TV. See [Architecture](/cleanyfin/design/architecture/) for how the four stacks realize it and [Existing Work](/cleanyfin/project/existing-work/) for the direct comparison.

## Sources

- Jellyfin Media Segments — <https://jellyfin.org/docs/general/server/metadata/media-segments/>
- SponsorBlock — <https://github.com/ajayyy/SponsorBlock>
- SponsorBlock API — <https://wiki.sponsor.ajay.app/w/API_Docs>
- MCF standard — <https://github.com/delight-im/MovieContentFilter>
- Jellyfin MCF port — <https://github.com/jacob-willden/jellyfin-plugin-moviecontentfilter>
- Kodi EDL — <https://kodi.wiki/view/Edit_decision_list>
- PlexAutoSkip — <https://github.com/mdhiggins/PlexAutoSkip>
- cleanvid — <https://github.com/mmguero/cleanvid>
- CleanStream — <https://github.com/ameen-roayan/stremio-cleanstream>
