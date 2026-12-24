# Cleanyfin research corpus

This corpus preserves research, proposals, and evidence. Owner decisions in [the public product decision record](../docs/src/content/docs/project/decisions.md) control intent; code and verified artifacts establish implementation status. [The docs source](../docs/src/content/docs/) holds maintained project explanations and decisions, and **Active Focus** in [the roadmap](../docs/src/content/docs/project/roadmap.md) is the sole unfinished-work list.

[Agent orientation](../.claude/00-INDEX.md), [the canonical delivery pattern](../.claude/13-DELIVERY-PATTERN.md), and [the historical delivery and marking-governance register](../.claude/41-QUESTIONS-RESOLVED.md) remain in `.claude/`. Its historical R16 onward identifiers are distinct from public product R16 and R17.

## How to read the corpus

| Folder | Purpose |
|---|---|
| [`00-inbox/`](00-inbox/) | Raw captures and unprocessed notes |
| [`01-working/`](01-working/) | A mixed corpus of dated research, proposals, measured evidence, and living guides, each with its own scope and limits |
| [`04-archive/`](04-archive/) | Historical material retained for provenance |

A **source snapshot** records what a dated study found. A **proposal** describes a possible design and does not imply owner approval or implementation. **Measured evidence** applies only to its recorded build, source, player, device, mode, and method. A **living guide** collects current procedures while retaining dated observations; its gates must still match current code and authority. Individual workstreams can contain more than one of these types.

Preserve dates, historical bodies, and cited paths. Opening qualifications explain supersession; the text below them remains evidence of what was understood or tested at that time. Historical results do not extend support to another player or release.

## Original source studies, 2026-07-21

These nine studies retain their July research date and historical findings. Their opening notes point to maintained explanations and superseding decisions.

- [Legal and intellectual-property research](01-working/legal-and-ip-landscape.md) covers the Family Movie Act, DMCA, and licensing research. Public product R15 later settled AGPL-3.0-or-later code and CC0-1.0 data; legal clearance is separate.
- [Prior art and open-source competitors](01-working/prior-art-and-oss-competitors.md) records dated ecosystem observations and citations.
- [Jellyfin integration mechanics](01-working/jellyfin-integration-mechanics.md) preserves the original API study, including proposal fields corrected by Spike B.
- [Federation architecture](01-working/federation-architecture.md) studies dumps, mirrors, matching, moderation, and curator models.
- [Tech stack and DevOps](01-working/tech-stack-and-devops.md) records the initial stack and deployment proposals.
- [Tagging taxonomy and data model](01-working/tagging-taxonomy-and-data-model.md) records initial schema and profile proposals.
- [Spike A, enforcement](01-working/spike-a-enforcement.md) studies user context in the segment pipeline. Metadata-response filtering is cooperative per-viewer filtering; it cannot force client actions or prevent access to original media. Public product R13 retains server-side enforcement longer term.
- [Spike B, segment write API](01-working/spike-b-segment-write-api.md) studies the plugin-owned write path and corrects the native DTO to `Id`, `ItemId`, `Type`, `StartTicks`, and `EndTicks`.
- [Spike C, client support](01-working/spike-c-client-support.md) is a July source study rather than a live compatibility matrix. Cleanyfin now defaults to `Commercial`; exact client behavior still requires evidence.

## Dated workstreams

| Workstream | Contents and limits |
|---|---|
| [Long-term architecture, 2026-10-07](01-working/long-term-architecture-2026-10-07/README.md) | Source studies, architecture and experiment proposals, review, and later lab evidence. Owner sequencing approval does not approve every proposal. |
| [Client ecosystem, 2026-11-21](01-working/client-ecosystem-2026-11-21/) | [Google TV client observations](01-working/client-ecosystem-2026-11-21/google-tv-clients.md), [upstream client research](01-working/client-ecosystem-2026-11-21/upstream-and-other-clients.md), and [temporary-copy legal research](01-working/client-ecosystem-2026-11-21/temporary-copies-and-family-movie-act.md). Dated observations and measurements do not certify an entire client fleet. |
| [Delivery design, 2026-11-21](01-working/delivery-design-2026-11-21/01-plan-and-mpv-adapter-design.md) | The initial source-bound plan and mpv adapter design with evidence references. [The preserved delivery pattern](../.claude/13-DELIVERY-PATTERN.md) states the canonical pattern; later historical admission decisions refine the gates. |
| [Playback paths, 2026-11-21](01-working/playback-paths-2026-11-21/README.md) | Comparison of four delivery approaches and scoped experiments. Research options are distinct from measured and admitted paths. |
| [Exact audio, 2026-11-22](01-working/exact-audio-2026-11-22/01-audio-at-the-join.md) | Desktop-mpv source studies and sample comparisons for specified fixtures and cut positions. Later boundary sweeps and admission rules qualify the results. |
| [Common formats, 2026-11-24](01-working/common-formats-2026-11-24/01-common-formats.md) | Format measurements, [boundary sweeps](01-working/common-formats-2026-11-24/02-boundary-sweep.md), [detector evidence](01-working/common-formats-2026-11-24/05-marked-detector.md), and the [living TV test runbook](01-working/common-formats-2026-11-24/04-tv-test-runbook.md). Historical one-position passes do not establish current admission. |
| [Marking foundation, 2026-11-24](01-working/marking-foundation-2026-11-24/01-marking-foundation-design.md) | Household capture, review, governance design, and [file-binding evidence](01-working/marking-foundation-2026-11-24/02-household-file-binding.md). The historical delivery register preserves the corresponding owner decisions; current code establishes implementation. |

[Testing approaches](01-working/testing-approaches.md) is a living guide started on 2026-11-25. It retains successful and failed observations and points to the TV runbook's current safety, qualification, consent, and restoration gates. Use those gates rather than treating an old result as permission for a new device run.
