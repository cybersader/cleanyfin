# Cleanyfin data model

Read [the maintained data model](../docs/src/content/docs/design/data-model.md) and [the concepts page](../docs/src/content/docs/design/concepts.md). Code, schemas, and verified artifacts establish actual storage and wire behavior; a research SQL sketch does not define a migration or API contract.

Jellyfin's shipped `MediaSegmentDto` has `Id`, `ItemId`, `Type`, `StartTicks`, and `EndTicks`, with no `StreamIndex` or `Action`. Cleanyfin's richer category and action metadata lives outside that DTO. [The July source study](../knowledge-base/01-working/spike-b-segment-write-api.md) preserves the correction and its provenance. See [the orientation index](00-INDEX.md) for source authority and [the public product decisions](../docs/src/content/docs/project/decisions.md) for owner intent.
