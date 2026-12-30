---
title: Prior Art
description: The parts bin — every mechanism Cleanyfin needs already existed somewhere, battle-tested; this is what it borrows and from where.
sidebar:
  order: 2
---

> Backed by the July 2026 baseline [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/). Cleanyfin is an assembly of proven pieces rather than a from-scratch invention; this page is the parts bin. For active Jellyfin content-filter projects checked on `2026-12-29`, see [Existing Work](/cleanyfin/project/existing-work/); for how Cleanyfin's pieces fit together, see [Architecture](/cleanyfin/design/architecture/).

When Cleanyfin began in July 2026, earlier tools covered separate pieces of content filtering rather than a combined Jellyfin workflow; by `2026-12-29`, other Jellyfin content-filtering projects with shared or bundled filter catalogs also existed (see [Existing Work](/cleanyfin/project/existing-work/)). Cleanyfin follows a borrow-first, simplify-first approach.

## Reference table

| Project | What it is | What Cleanyfin borrows | Link |
|---|---|---|---|
| **SponsorBlock / SponsorBlockServer** (ajayyy) | Reference model for crowdsourced timestamped segments, voting, VIP overrides, public database dumps, open API, and privacy-preserving hash-prefix queries on Postgres or SQLite. | Core server pattern: public dumps, turnkey read-only mirrors, hash-prefix k-anonymity lookups, and account-free pseudonymous identity, hardened with Ed25519 signing and moderator approval (R02, R03, R08). | [server](https://github.com/ajayyy/SponsorBlockServer), [API](https://wiki.sponsor.ajay.app/w/API_Docs) |
| **Intro Skipper** (intro-skipper) | Widely installed Jellyfin plugin that detects intros and credits via audio fingerprinting and hosts its own segment endpoints. | Reference for Jellyfin Media Segments integration mechanics and confirming that Cleanyfin should host its own authenticated write routes rather than depend on Intro Skipper's internal DB (R04, R14). | [repo](https://github.com/intro-skipper/intro-skipper) |
| **TheIntroDB** (jellyfin-plugin) | Crowdsourced timestamp DB (intro, recap, credits, preview) keyed by TMDB ID and surfaced as Jellyfin Media Segments. | Proof that a remote crowdsourced segment API feeding `IMediaSegmentProvider` works cleanly in Jellyfin (R02, R04). | [repo](https://github.com/TheIntroDB/jellyfin-plugin) |
| **Chapter Segments Provider** (Jellyfin official) | Reference plugin turning chapter markers into Media Segments. | Minimal `IMediaSegmentProvider` contract shape (R02). | [Media Segments docs](https://jellyfin.org/docs/general/server/metadata/media-segments/) |
| **segment-editor** (intro-skipper) | Web UI to create, edit, and delete segments while watching in a player. | Design inspiration for frictionless in-player marking and review workflows (R02). | [repo](https://github.com/intro-skipper/segment-editor) |
| **endrl/jellyfin-plugin-edl** + **EdlToMediaSegments** | Jellyfin plugins bridging Kodi `.edl` sidecars into native Media Segments. | Reinforces 3-column `.edl` as a first-class portable interop format for Kodi and MPlayer users (R11). | [jellyfin-plugin-edl](https://github.com/endrl/jellyfin-plugin-edl) |
| **cleanvid** (mmguero) | Reads `.srt` subtitles, mutes profanity via FFmpeg, and exports EDL and PlexAutoSkip JSON. | Inspiration for local suggestion-only subtitle profanity scanning (human-gated under R10, never mutating media files under R01). | [repo](https://github.com/mmguero/cleanvid) |
| **monkeyplug** (mmguero) | Speech-recognition profanity detection (Whisper/Vosk) for media without subtitles. | Reference for potential future local speech-assisted suggestion workflows (subject to R10 human gating and R16 local-audio evaluation). | [repo](https://github.com/mmguero/monkeyplug) |
| **PlexAutoSkip** (mdhiggins) | Server-side Python skipping and muting for Plex with per-client and per-user filters, in maintenance mode with no shared DB. | Inspiration for per-viewer filtering and a clear lesson on why a shared crowdsourced Hub matters (R09). | [repo](https://github.com/mdhiggins/PlexAutoSkip) |
| **stremio-cleanstream** (ameen-roayan) | Stremio addon with nudity/violence/language/drugs/fear severity tiers, community voting, and MCF import/export. | Validation of crowdsourced content filtering and `.mcf` interop on another player (R05, R11). | [repo](https://github.com/ameen-roayan/stremio-cleanstream) |
| **Kodi EDL format** | Portable edit-decision format (`startSeconds endSeconds action`: 0=cut, 1=mute, 2=scene, 3=commercial) supported by Kodi and MPlayer (mpv uses its own `# mpv EDL v0` format). | First-class export target delivering mute and skip lists for Kodi and MPlayer alongside live Web/TV muting (R07, R11). | [Kodi wiki](https://kodi.wiki/view/Edit_decision_list) |
| **MovieContentFilter (MCF) standard** (delight-im) | Open `.mcf`/WebVTT filter format and taxonomy with skip and mute actions. | First-class local import/export interchange format (`1.1.0`), respecting license boundaries (R11, R15; see [Existing Work](/cleanyfin/project/existing-work/)). | [repo](https://github.com/delight-im/MovieContentFilter), [site](https://www.moviecontentfilter.com/) |

## What this tells us

- **The architecture is proven.** SponsorBlockServer and TheIntroDB demonstrated remote crowdsourced segments over Jellyfin Media Segments, while `segment-editor` demonstrated in-player timestamp capture. Cleanyfin's contribution is uniting them with per-viewer profiles, curators, mirrors, and couch marking. See [Existing Work](/cleanyfin/project/existing-work/).
- **Interop respects license boundaries (R11, R15).** Cleanyfin supports local `.mcf` (1.1.0) and Kodi/MPlayer `.edl` import and export so households are never locked in. Because MCF and SponsorBlock datasets use **CC BY-NC-SA 4.0** while Cleanyfin's public Hub dataset is **CC0-1.0** (R15), third-party imports are tagged `external-import` and blocked from Hub sharing so the CC0 corpus stays rights-clean.
- **Automation is a suggestion engine, never a source of truth (R10).** Local subtitle scans help reviewers catch language quickly (with SDH and homograph guardrails), and every match still requires human approval before activating or sharing.
- **Native mute remains upstream-gated (R07).** While Jellyfin's native Media Segments mute request ([#3396](https://features.jellyfin.org/posts/3396/api-support-for-muting-media-for-content-filtering-plugin-support)) remains open, `main` adds live per-viewer profanity muting in Jellyfin Web and an experimental Google TV muting prototype (unreleased and not yet tried end-to-end on a real screen), alongside Kodi/MPlayer `.edl` and `.mcf` exports without pretending every client has native mute yet.

## Sources

Full citations, confidence levels, and commercial reference points (ClearPlay, VidAngel, and TVGuardian) live in [prior-art-and-oss-competitors](/cleanyfin/research/prior-art-oss/).
