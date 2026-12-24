# Cleanyfin project context

Cleanyfin is an open-source, self-hosted content-filtering layer for Jellyfin. A household can mark and review scenes locally, apply viewer preferences on supported cooperative playback paths, and optionally share metadata with a community Hub. Shared timestamps and categories never require sharing the household's media.

## Authority and current status

- Owner decisions in [the public product decision record](../docs/src/content/docs/project/decisions.md) control intent. This orientation file does not override them.
- Code and verified artifacts establish implementation status. Check the newest branch and open work before relying on a dated status claim.
- [The docs source](../docs/src/content/docs/) holds maintained project explanations and decisions. Begin with [Start here](../docs/src/content/docs/start-here.md) and [Architecture](../docs/src/content/docs/design/architecture.md).
- **Active Focus** in [the roadmap](../docs/src/content/docs/project/roadmap.md) is the sole unfinished-work list. [FOCUS](FOCUS.md) points there without duplicating release inventory.
- [The working research corpus](../knowledge-base/01-working/) contains dated research, proposals, and evidence with their own scopes and limits. Use [its index](../knowledge-base/README.md) to identify the kind of claim being made.
- `.claude/` supplies agent orientation, preserved delivery-pattern guidance, and historical decision records. [The index](00-INDEX.md) maps each topic to its maintained page.

## Product boundaries

The public decision record defines the metadata-only boundary (R01), cooperative-first sequencing with server-side enforcement retained longer term (R13), and AGPL-3.0-or-later code with CC0-1.0 data (R15). Metadata response filtering selects per-viewer metadata; clients still decide whether to act, and original-media access is a separate boundary. Do not describe it as unbypassable enforcement.

Public product R16 is the provisional local-only review audio preview, limited to 15 seconds and subject to evaluation. Public product R17 deprioritizes routine per-movie temporary unlock requests. Read the full decisions before changing their scope. Metadata-only distribution does not establish legal, patent, trademark, or import clearance.

A plugin-only household install must remain useful. The Go Hub supports optional community sharing and distribution; it is not a prerequisite for local marking. Keep setup simple, use established upstream interfaces where possible, and state the limits of each measured player and output mode.

## Preserved delivery guidance

[13-DELIVERY-PATTERN](13-DELIVERY-PATTERN.md) remains the canonical delivery-pattern document. [41-QUESTIONS-RESOLVED](41-QUESTIONS-RESOLVED.md) preserves the historical delivery and marking-governance register, including a separate R16 onward numbering sequence. Those historical identifiers must be qualified when cited because they overlap public product decision numbers. Preserve existing paths used by code and documentation.

For builds and checks, use [CONTRIBUTING](../CONTRIBUTING.md). Keep credentials, private addresses, personal library titles, and household details out of this public repository.
