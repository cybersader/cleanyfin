---
title: The Problem
description: Why safe, per-profile content filtering on a self-hosted Jellyfin library was hard to build, and the precise legal line Cleanyfin stays behind.
sidebar:
  order: 1
---

## The want

People run their own Jellyfin server and want to watch mainstream movies and shows **without the objectionable parts** (profanity, sex and nudity, graphic violence, and gore) configured **per viewer profile** so kids get one filter, teens get another, and adults watch unfiltered on the same server (R17). This is the ClearPlay and VidAngel viewing experience brought to a self-hosted library.

## Why it wasn't solved before

Two walls stood in the way, and Cleanyfin exists to get past both.

1. **Existing OSS options were fragmented when Cleanyfin began (July 2026).** At that time, the only prior Jellyfin-specific content-filter plugin found (`jacob-willden/jellyfin-plugin-moviecontentfilter`) was in early development with no published releases, no crowdsourced database, no moderation, no federation, and no in-player marking (consuming local `.mcf` files only). Adjacent tools each solved a single slice: SponsorBlock solved crowdsourced timestamps for YouTube ads, `cleanvid` handled local subtitle profanity, and `PlexAutoSkip` served single-instance Plex libraries with no shared database. By `2026-12-29`, other open-source Jellyfin content-filtering projects with shared or bundled filter catalogs also existed, including [AngelFin](https://github.com/chiappone/angelfin-plugin), [Editarr](https://github.com/Editarr-EDL/Editarr) (with [jellyfin-edl](https://github.com/Editarr-EDL/jellyfin-edl)), and [gneely74/jellyfin-plugin-contentfilter](https://github.com/gneely74/jellyfin-plugin-contentfilter). See [Existing Work](/cleanyfin/project/existing-work/) and [Prior Art](/cleanyfin/project/prior-art/) for checkable facts on each.
2. **The legal history scared builders away.** Anyone who looked at this space saw VidAngel hit with a **~$62.4M jury verdict** (later settled for $9.9M after Chapter 11). That verdict chilled open-source work across the whole category, even though the verdict was about *how* VidAngel operated rather than about filtering itself.

## The legal line — precisely

The **Family Movie Act** (17 U.S.C. §110(11), enacted 2005-04-27, Pub. L. 109-9) is a statutory safe harbor. It exempts from copyright infringement the **real-time "making imperceptible"** (skipping or muting) of *limited portions* of a motion picture, during private home viewing, **from an authorized copy**, **provided no fixed copy of the altered version is created**. It explicitly protects providing the enabling technology, not just end-user viewing. Four load-bearing conditions define the line:

| Condition | Meaning for Cleanyfin |
|---|---|
| "making imperceptible" only | Skipping and muting are allowed; adding replacement audio or video is not. |
| "authorized copy" | The source must be the user's own lawfully obtained file. |
| "private home viewing" | Household playback, never public redistribution. |
| "no fixed copy" of the edit | Never export or bake a cleaned MP4; filter live at playback time. |

**ClearPlay (legal, 20+ years):** ships a timeline edit list while the user's own player skips or mutes the user's own copy. No A/V is redistributed, and it has never been enjoined. That is the architecture Cleanyfin follows.

**VidAngel (lost):** decrypted DRM on physical discs (DMCA §1201 anti-circumvention carries strict liability independent of copyright infringement) and streamed its own decrypted copies. The Family Movie Act did not cover VidAngel because the copies were neither authorized nor unfixed. Those are the exact two things Cleanyfin must never do.

Two more legal foundations reinforce the model: timestamp and category lists are **uncopyrightable facts** (*Feist*, the basis SponsorBlock has run on openly since 2019), and public Hub operators can pair moderation with **DMCA §512** notice-and-takedown hygiene (registered agent plus permanent takedowns).

## What Cleanyfin solves — and the constraint it lives under

**Cleanyfin is the crowdsourced segment layer that makes a self-hosted Jellyfin library watchable per viewer profile** by combining a shared moderated Hub, turnkey mirrors and curators, per-viewer Jellyfin filtering (cooperative first, with server-side enforcement retained on the longer-term roadmap under R13), and frictionless couch marking.

It can only exist by staying strictly on the ClearPlay side of the line. That is **R01, the legal keystone**: metadata only, never media. The federated database contains **only** release identifiers, integer millisecond in/out points, categories, severities, actions, calibrations, optional public external ID links, and moderation/curator records. Cleanyfin never uploads, hosts, caches, proxies, or decrypts A/V on a Hub, never touches DRM, and never creates a fixed edited copy of any film. *(For local household review, [R16](/cleanyfin/project/decisions/) provisionally allows a bounded 15-second unstored FFmpeg audio preview strictly inside the household server, and [R20](/cleanyfin/project/decisions/) allows local unstored edge-finder video decoding; sending up to 24 small scene stills to a user-configured outside vision model is blocked by default under **Never** unless an administrator chooses **Ask each time** or **Always**.)*

**Honest scope limits (not glossed):**
- The Family Movie Act is **U.S.-only** (with no EU or UK equivalent), so federation stays jurisdiction-aware and independent node operators bear their own local risk.
- Upstream Jellyfin Media Segments still has **no native mute action** (feature request #3396 remains open). On `main` (unreleased and not yet tried end-to-end on a real screen), Cleanyfin bridges this with **live per-viewer profanity muting in Jellyfin Web**, an **experimental Google TV live muting prototype**, and portable Kodi/MPlayer `.edl` and `.mcf` exports (mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`), while being honest that other native Jellyfin clients still skip only (R07).

## Sources

- Family Movie Act text — <https://www.copyright.gov/legislation/pl109-9.html>
- VidAngel verdict — <https://variety.com/2019/biz/news/vidangel-jury-verdict-damages-1203245947>
- ClearPlay model — <https://en.wikipedia.org/wiki/ClearPlay>
- DMCA §1201 — <https://www.copyright.gov/1201/>
- Feist / database license basis — <https://github.com/ajayyy/SponsorBlock/wiki/Database-and-API-License>
