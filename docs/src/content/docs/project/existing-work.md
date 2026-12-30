---
title: Existing Work & cleanyfin's Opening
description: Other Jellyfin content-filter projects, the Movie Content Filter standard, and how Cleanyfin's design compares.
sidebar:
  order: 3
---

> Backed by the July 2026 baseline [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) and updated on `2026-12-29` with newer Jellyfin projects. This page records other Jellyfin content-filtering projects, the MCF standard behind interop, and what Cleanyfin focuses on. For the broader parts bin, see [Prior Art](/cleanyfin/project/prior-art/).

## Early Jellyfin prior art (July 2026)

**`jacob-willden/jellyfin-plugin-moviecontentfilter`** was the only Jellyfin-specific content-filter plugin found when Cleanyfin began in July 2026.

- Small single-developer repository (~17 stars, ~15 commits, GPL-3.0, C# and HTML).
- Self-described as early work-in-progress with no published releases.
- Built on the VideoSkip browser extension and Intro Skipper with choice-based skip/mute (the same metadata-only posture Cleanyfin requires under R01).
- Consumes **local `.mcf` files**, shipping no crowdsourced database, no moderation, no federation or mirrors, no per-viewer profiles, and no in-player marking.

## Other Jellyfin content-filter projects (checked 2026-12-29)

Since Cleanyfin started, other open-source Jellyfin content-filtering projects with shared or bundled filter catalogs have been published. Each entry below states checkable facts from its repository or public endpoint as of `2026-12-29`:

- **AngelFin** ([chiappone/angelfin-plugin](https://github.com/chiappone/angelfin-plugin), [angelfin.app](https://angelfin.app), [angelfin.media](https://angelfin.media)): MIT-licensed Jellyfin `12.4` (.NET 10) plugin (latest release `v0.5.4.0` on `2026-12-26`) paired with the public AngelFin Community filter registry (`https://angelfin.media/api/registry/v1/filters`, returning live movie filters with TMDB IDs, edition runtimes, and mute/skip counts when checked on `2026-12-29`). According to its README, the plugin supports per-user categories, severity floors, and mute/skip/ignore overrides, matches by TMDB/IMDb ID and runtime, coordinates Jellyfin mute/unmute and seek commands during playback, and includes local subtitle, AI, and Trickplay draft generation with Community registry lookup and publication workflows.
- **Editarr and `jellyfin-edl`** ([Editarr-EDL/Editarr](https://github.com/Editarr-EDL/Editarr), [Editarr-EDL/jellyfin-edl](https://github.com/Editarr-EDL/jellyfin-edl), [editarr.org](https://editarr.org)): GPL-3.0 self-hosted Jellyfin companion app (latest release `v0.1.31` on `2026-12-22`) paired with the AGPL-3.0 `jellyfin-edl` plugin (latest release `v1.0.1` on `2026-12-14`, targeting Jellyfin `12.0`). According to their READMEs, Editarr signs in with Jellyfin accounts, runs local AI audio, visual, and credits scans, exports per-user or default Simple EDL (`.edl`) and Movie Content Filter (`.mcf`) sidecars served by `jellyfin-edl`, and includes optional community filter sharing ("Find Filters" in an item's Community tab).
- **`gneely74/jellyfin-plugin-contentfilter`** ([gneely74/jellyfin-plugin-contentfilter](https://github.com/gneely74/jellyfin-plugin-contentfilter)): GPL-3.0-only Jellyfin plugin (`targetAbi` `10.11.0.0`, plugin `manifest.json` up to `1.0.66.0` on `2026-12-23`, latest GitHub Release `v1.0.64` on `2026-11-16`). According to its README, it scans media with a local Ollama vision and audio model, stores WebVTT-based `.jcf` sidecars (and parses legacy `.mcf` files), issues skip/mute commands from a session playback monitor, and bundles a repository database of over 700 movies and TV shows with over 12,400 cues plus community timestamp import tools.

## The standard behind it — interoperate, don't dismiss

**`delight-im/MovieContentFilter` (MCF)** is the real prior-art standard: an AGPL-3.0 open `.mcf`/WebVTT filter format, a content taxonomy (violence, sex/nudity, profanity, drugs across low/medium/high with skip or mute), and a crowdsourced filter site (`moviecontentfilter.com`, filters licensed **CC BY-NC-SA 4.0**).

Cleanyfin treats `.mcf` as a **first-class local import/export interop format** (R11) rather than a rival to replace. Because MCF's crowdsourced filters are licensed CC BY-NC-SA 4.0 and Cleanyfin's public dataset is dedicated under **CC0-1.0** (R15), Cleanyfin never bulk-ingests CC BY-NC-SA datasets into the Hub and enforces an explicit `external-import` gate that keeps imported third-party `.mcf` files strictly local to the household.

## What Cleanyfin focuses on

Cleanyfin is one of several projects working in this space as of `2026-12-29`. Its specific combination of choices is:

| # | Area | Cleanyfin's approach | Related projects (checked 2026-12-29) |
|---|---|---|---|
| 1 | **Shared filter data and licensing** | Self-hostable Go Hub with Ed25519 signing, mandatory moderator approval, verified-voter quorum, no account wall, and a **CC0-1.0** dataset | SponsorBlock (YouTube), CleanStream (Stremio), MCF site, AngelFin Community registry, Editarr optional community sharing, `gneely74` bundled JCF database |
| 2 | **Mirrors and curators** | Offline household mode, paged public dumps, turnkey self-syncing read-only mirrors, subscribable curators, and signed Git bundles | SponsorBlock public dumps |
| 3 | **Per-viewer Jellyfin playback** | Native `IMediaSegmentProvider` skips filtered per viewer via `MediaSegmentsActionFilter` and `/cleanyfin/profiles`, plus live Web muting and experimental Google TV muting (cooperative first per R13, routine unlocks deprioritized per R17) | AngelFin (session mute/seek commands with per-user rules), Editarr + `jellyfin-edl` (per-user EDL/MCF sidecar routes), `gneely74` (session monitor with per-category actions), TheIntroDB (intros only) |
| 4 | **Couch marking and review** | Jellyfin Web OSD, `/cleanyfin` phone shortcut, Google TV Quick-Mark companion, `/cleanyfin/review` trimmer, and `/cleanyfin/tools` | `segment-editor` (in-player Media Segments editor), Editarr (web review UI) |

Cleanyfin combines SponsorBlock's open dump-and-mirror model, Jellyfin's native Media Segments and per-viewer profile filtering, couch-friendly marking across Web/phone/TV, and `.mcf`/`.edl` interop on a single self-hostable stack (R02, R03, R06, R08, R09, R11, R15).

## Honest caveats

- **Native mute gap (R07):** Upstream Jellyfin Media Segments still has no native mute action (feature request [#3396](https://features.jellyfin.org/posts/3396/api-support-for-muting-media-for-content-filtering-plugin-support)). On `main` (unreleased and not yet tried end-to-end on a real screen), Cleanyfin adds **live per-viewer profanity muting in Jellyfin Web** and an **experimental Google TV muting prototype**, alongside Kodi/MPlayer `.edl` and `.mcf` exports (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`), while keeping native skips honest.
- **Cooperative first, enforcement longer term (R13):** Per-viewer profile filtering is merged on `main` for cooperative Jellyfin clients (unreleased and not yet tried on a real screen); genuine bypass-resistant server-side enforcement remains a separately gated longer-term track on the [Roadmap](/cleanyfin/project/roadmap/).
- **Pragmatic federation (R03, R09):** Instead of heavy S2S protocols, Cleanyfin provides public dumps, turnkey self-syncing read-only mirrors, multi-mirror failover, and deterministic Ed25519-signed Git curator bundles (`hubctl`).

## Sources

Direct-competitor and MCF detail from July 2026, plus SponsorBlock, TheIntroDB, and segment-editor comparisons, are cited in [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/) (findings F1, F2, F4, F5, F6; recommendation R6). Primary sources checked on `2026-12-29` for newer Jellyfin projects:

- AngelFin: <https://github.com/chiappone/angelfin-plugin>, <https://angelfin.app>, <https://angelfin.media/api/registry/v1/filters?limit=1>
- Editarr and `jellyfin-edl`: <https://github.com/Editarr-EDL/Editarr>, <https://github.com/Editarr-EDL/jellyfin-edl>, <https://editarr.org>
- `gneely74/jellyfin-plugin-contentfilter`: <https://github.com/gneely74/jellyfin-plugin-contentfilter>, <https://raw.githubusercontent.com/gneely74/jellyfin-plugin-contentfilter/main/manifest.json>
