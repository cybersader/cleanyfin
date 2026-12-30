---
title: Concepts — The Primitives
description: A plain-language glossary of the load-bearing nouns the whole cleanyfin system is built from.
sidebar:
  order: 1
---

> Plain-language glossary of the nouns the whole system is built from. Backed by the deep-dives [taxonomy & data model](/cleanyfin/research/taxonomy/) and [federation architecture](/cleanyfin/research/federation/). For the concrete schema see [Data Model](/cleanyfin/design/data-model/); for the decision log see [Decisions](/cleanyfin/project/decisions/).

These are the load-bearing terms. Everything else (plugin, Hub, Web UI, TV companion, and standalone PWA) is machinery that moves these objects around. Read top to bottom because each builds on the one above.

```text
TITLE ──has many──▶ RELEASE ──identified by──▶ FINGERPRINT (+ v1/v2 CALIBRATION per local file)
                       │
                       └──has many──▶ SEGMENT ──carries──▶ CATEGORY + SEVERITY + ACTION
                                          │                        ▲
   SUBMITTER signs ┘    CURATOR locks ┘   │                        │
                                          └── PROFILE resolves per-viewer skips and live mutes
```

## SEGMENT — the core primitive

A **segment** is one tagged in/out span on a specific release: *"from 00:12:03 to 00:12:29 there is strong violence."* It is a row of metadata (start and end times, category, severity, default action, submitter key ID, votes, verified tallies, moderation status, and optional curator endorsements) and **never any audio or video**. That metadata-only shape is the legal keystone (R01): Cleanyfin ships timestamps, and the user's own player does the skipping or muting. Times are stored canonically as **integer milliseconds** and converted to Jellyfin ticks or EDL float seconds only at the playback or export boundary (see [Data Model](/cleanyfin/design/data-model/)).

## CATEGORY + SEVERITY — what kind, how much (R05)

Every segment names exactly one **category** from a **fixed set of 9** (closed for v1 so federated data stays consistent; free-form `tags` absorb the long tail):

`profanity`, `sexual_dialogue`, `sex_scene`, `nudity`, `violence`, `gore`, `disturbing`, `substance_use`, and `crude`.

Each also carries an ordinal **severity 0 to 3**, mirroring ClearPlay's ladder: `0` none/absent, `1` mild/implied, `2` strong/explicit, and `3` extreme/graphic. Severity lets 9 sliders replace VidAngel's ~80 per-title toggles. A viewer's profile enables or disables filtering per category and sets a minimum severity (`0` to `3`); when filtering is enabled for a category, any segment at or above that threshold is filtered.

## ACTION — what the player does (R06, R07)

The **action** enum specifies how a filtered segment is handled: `mute` (silence audio while keeping the picture and plot), `skip` (jump past the span), or `mark` (flag without cutting). `blur` and `crop` are schema-reserved for future video-masking support and are not implemented for cooperative playback. Each segment stores a default action (`profanity`, `sexual_dialogue`, and `crude` default to `mute`; `sex_scene`, `nudity`, `violence`, `gore`, and `disturbing` default to `skip`; `substance_use` defaults to `mark`), and the viewer's profile resolves what applies at playback.

Because native Jellyfin Media Segments still have no built-in mute action (upstream request #3396), Cleanyfin emits `skip` segments as Jellyfin Media Segments (default `Commercial`) while serving `mute` spans separately on `/Cleanyfin/marking/items/{itemId}/mutes` for **live Jellyfin Web profanity muting** (`osd.js`) and the **experimental Google TV live muting prototype** (`TvLiveMuteController`), both merged on `main` (unreleased and not yet tried end-to-end on a real screen), alongside portable Kodi/MPlayer `.edl` and `.mcf` exports (R07; mpv uses its own `# mpv EDL v0` format, not 3-column Kodi/MPlayer `.edl`). `mute` segments are never silently converted into skips.

## RELEASE + FINGERPRINT + CALIBRATION — matching the right file (R04)

A timestamp is worthless against the wrong rip. A **release** is one specific encode or cut of a title (theatrical, extended, or TV edit). It is identified by a **fingerprint** made from an OpenSubtitles **moviehash** (file size plus first and last 64 KiB) paired with **exact duration** in milliseconds. Segments key to the release fingerprint, never to a local file path.

When a household owns a different rip of the same film, the plugin can discover candidate releases locally via the ETag-cached **Private Movie Catalog** (`GET /api/v1/catalog`) and apply an approved **v1 fixed-offset** or **v2 affine/piecewise calibration** (computed locally from subtitle timing without uploading subtitle text). When no exact match or verified approved calibration exists, Cleanyfin **fails safe** and applies no community segments rather than silently mis-timing a family filter.

## PROFILE — who is watching (R13, R17)

A **profile** (configured per Jellyfin account at `/cleanyfin/profiles`, with **Kids**, **Teens**, **Adults / Unfiltered**, and custom presets, plus optional fallback to Jellyfin's built-in parental-rating limits) sets each viewer's per-category severity thresholds. On `GET /MediaSegments/{itemId}`, `MediaSegmentsActionFilter` filters Cleanyfin's emitted skip segments for the signed-in viewer while leaving segments from other providers untouched, and `/Cleanyfin/marking/items/{itemId}/mutes` resolves the viewer's live mute spans.

Per [R17](/cleanyfin/project/decisions/), per-viewer profiles are the primary way households give different family members different rules on the same server; viewer-initiated routine "ask for a bypass" or temporary per-movie unlock flows are intentionally deprioritized. Under [R13](/cleanyfin/project/decisions/), these cooperative client profiles (merged on `main`) come first while server-side bypass-resistant enforcement remains on the longer-term roadmap.

## CURATOR / trust circle — whose standards you follow (R09)

A **curator** is a verified contributor whose segment set households can *subscribe* to inside one open dataset. Rather than running separate servers per community, conflicting norms coexist as competing or overlapping segment sets resolved locally inside the Jellyfin plugin with a strict per-category precedence order: **household marks > subscribed curator locked segments > subscribed curator endorsed segments > general approved community segments**. Curators can also publish deterministic Ed25519-signed Git bundles via `hubctl`.

## SUBMITTER — pseudonymous signed identity (R08)

A **submitter** is identified by a local **Ed25519 signing key** (`ed25519:<32 hex>`), with no email or password account wall. Lookups use **5-character SHA-256 hash-prefix k-anonymity queries** to reduce disclosure of which title a household is playing (a small bucket can still identify a release). Abuse resistance comes from Ed25519 request signing (`cleanyfin-request-v1`), **mandatory moderator approval** (pending rows are never served by default), **verified-voter takedown quorum** (`CLEANYFIN_HIDE_QUORUM`), permanent DMCA/emergency takedowns, per-IP and per-key rate limits, and optional invite-only submission policy (`CLEANYFIN_SUBMISSION_POLICY=verified`). Automated subtitle scans enter strictly as local proposals and require human confirmation before becoming active skips, mutes, or Hub submissions (R10).

---

**How they fit:** a `SUBMITTER` signs a `SEGMENT` (with `CATEGORY`, `SEVERITY`, and `ACTION`) on a `RELEASE` identified by a `FINGERPRINT` (optionally bridged by a v1 or v2 `CALIBRATION`); a household's `PROFILE` and its subscribed `CURATOR`s decide which skips and live mutes apply at playback. The concrete 11-table Hub schema lives in [Data Model](/cleanyfin/design/data-model/); how segments are created, moderated, and mirrored lives in [Contribution Workflows](/cleanyfin/design/contribution-workflows/); and the honest tensions live in [Trade-offs](/cleanyfin/project/tradeoffs/).
