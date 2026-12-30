---
title: Design Principles
description: The rules every cleanyfin design decision is checked against, derived from the project's hard constraints.
sidebar:
  order: 3
---

Use these principles as a checklist whenever evaluating a feature or architectural change.

1. **Metadata only, never media.** Ship only timestamps, category metadata, calibrations, and edit-decisions (EDL or Media Segments), applied to media the user already owns in the user's own player. Never host, cache, transcode, proxy, decrypt, or export a frame of A/V over any network, and never create a fixed edited copy of any film. *Why:* that is the exact legal line between ClearPlay (20+ years legal) and VidAngel (~$62M verdict). (R01; see [R16](/cleanyfin/project/decisions/) for the provisional local-only unstored 15-second review audio preview under test; [legal research](/cleanyfin/research/legal/)) **Approved exception ([R20](/cleanyfin/project/decisions/), 2026-12-25):** to suggest where a marked scene starts and ends, the [edge finder](/cleanyfin/design/edge-finder/) decodes a short stretch inside the household without storing it. It sends small stills to an outside picture model only if an administrator adds one and changes the rule from **Never**, the default. A Hub still receives metadata only. **Approved exception ([R16](/cleanyfin/project/decisions/), 2026-12-30):** the review pages show a small still of the chosen moment while the video loads, made by the household's own Jellyfin server and never stored.

2. **Super-easy setup is a feature, not an afterthought.** Installing the plugin takes one catalog URL, standing up a Hub or read-only mirror takes one `docker compose up` (or a single static binary), and taking a consistent Hub backup is one `hubctl backup` command. *Why:* a non-expert household admin should be running in minutes without fragile infrastructure. ([tech-stack research](/cleanyfin/research/tech-stack/))

3. **Simplify first; defer distributed-systems machinery.** Prefer boring, proven, low-maintenance tech. Public dumps, self-syncing read-only mirrors, and signed Git curator bundles deliver real federation without ActivityPub, Nostr, Matrix, or shared-DB CRDTs. *Why:* keeps Cleanyfin maintainable rather than turning it into a distributed-systems research project. (R03; [federation research](/cleanyfin/research/federation/) R6)

4. **No forced accounts.** Contribution safety comes from local Ed25519 signing keys, mandatory moderator approval, verified-voter takedown quorum, curator locks, rate limits, and optional invite-only submission policy (`CLEANYFIN_SUBMISSION_POLICY=verified`), never from an email or password wall. *Why:* protects privacy while providing real abuse resistance. (R08)

5. **No hyperscalers, no Kubernetes.** Self-hosting is the target; resilience is single-node (`restart: unless-stopped`, `/healthz` and `/readyz` probes, and `hubctl backup` or Litestream replication). *Why:* orchestrators break the 5-minute self-host promise. ([tech-stack research](/cleanyfin/research/tech-stack/) R5)

6. **Build on upstream Jellyfin, don't fork it.** Register as a standard `IMediaSegmentProvider`, filter per signed-in viewer via `MediaSegmentsActionFilter`, inject Web OSD marking and live muting strictly in memory, and keep TV players like Wholphin untouched while tracking upstream mute progress (#3396). *Why:* inherits client support and keeps upgrades manageable across Jellyfin releases. (R02, R07; [Jellyfin integration research](/cleanyfin/research/jellyfin/))

7. **Fail safe on low match confidence.** Segments key to `(moviehash + exact duration)`, bridged across rips only through local Private Movie Catalog discovery and approved v1/v2 calibrations verified against exact runtime. When no verified match exists, apply no community segments rather than silently mis-timing a family filter. *Why:* wrong timestamps are the #1 correctness risk and a trust-breaker for a family-safety tool. (R04; [federation research](/cleanyfin/research/federation/) R3)

8. **Automation suggests; humans confirm.** Subtitle word-list profanity scans (with SDH and homograph guardrails) and any future automated detectors write local proposals only; a human reviewer must explicitly accept them before they become active skips, live mutes, or Hub submissions, and Hub moderators must approve community rows before they are served by default. *Why:* a family-safety tool cannot ship unreviewed false positives or false negatives. (R08, R10)

9. **Subsidiarity via curators, one open dataset.** Different communities filter differently. Modeled as subscribable curator profiles inside one open dataset with strict local precedence (**household marks > subscribed curator locked > subscribed curator endorsed > general approved**), conflicting norms coexist without fracturing into isolated servers. *Why:* honors community diversity with clean, auditable local rules. (R09; [federation research](/cleanyfin/research/federation/) R5)

10. **Open data, anti-lock-in.** All code is licensed **AGPL-3.0-or-later** and the community dataset is dedicated under **CC0-1.0** (R15). The full dataset publishes as paged public dumps, read-only mirrors are a turnkey feature, and `hubctl` exports deterministic Ed25519-signed Git curator bundles. *Why:* the open dataset belongs to everyone and survives any single Hub disappearing. (R03, R11, R15; [legal research](/cleanyfin/research/legal/) R4)

---

**The two-line test.** Before adding any feature, ask two questions: *(a) Does it transmit audio, video, screenshots, or subtitle text off the household server, decrypt DRM, or create a fixed edited copy of a film?* If yes, stop because it violates Principle 1. The only approved exceptions are the ones listed there, and a new one needs a recorded owner decision. *(b) Does it make 5-minute self-hosting harder or introduce an account wall, orchestrator, or heavy S2S protocol?* If yes, justify it hard against Principles 2 through 5.

See also: [Vision](/cleanyfin/vision/vision/), [Trade-offs](/cleanyfin/project/tradeoffs/), and [Open Questions](/cleanyfin/project/open-questions/).
