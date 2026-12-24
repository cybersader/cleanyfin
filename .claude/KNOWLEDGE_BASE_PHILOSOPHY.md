# Knowledge base philosophy

Keep knowledge readable, traceable, and useful across sessions. Give each claim a clear home so research, owner intent, and implementation status do not drift into competing accounts.

## Authority and document roles

1. Owner decisions in [the public product decision record](../docs/src/content/docs/project/decisions.md) control intent.
2. Code and verified artifacts establish implementation status. Compare status claims with the newest branch and open work before relying on them.
3. [The docs source](../docs/src/content/docs/) holds maintained project explanations and decisions.
4. **Active Focus** in [the roadmap](../docs/src/content/docs/project/roadmap.md) is the sole unfinished-work list.
5. [The working corpus](../knowledge-base/01-working/) contains dated research, proposals, and evidence with their own scopes and limits. A folder name does not grant approval or make an old result current.
6. `.claude/` supplies agent orientation, preserved delivery-pattern guidance, and historical decision records. [The index](00-INDEX.md) explains which records remain substantive and which are pointers.

## Research organization

| Folder | Purpose |
|---|---|
| [`00-inbox/`](../knowledge-base/00-inbox/) | Raw captures and unprocessed notes |
| [`01-working/`](../knowledge-base/01-working/) | Dated source studies, proposals, measured evidence, and living guides |
| [`04-archive/`](../knowledge-base/04-archive/) | Historical material retained for provenance |

Use [the corpus index](../knowledge-base/README.md) to distinguish these document types. Preserve research dates, source versions, evidence receipts, and limitations. Mark a superseded study at its opening so a reader sees the qualification before the historical findings. Do not infer present compatibility from a past result on another player, version, or output route.

## Session workflow

Start with [the project entry point](../docs/src/content/docs/start-here.md), [PROJECT_CONTEXT](PROJECT_CONTEXT.md), and [FOCUS](FOCUS.md). Follow the relevant topic pointer to the maintained explanation, then inspect source and artifacts for claims the task depends on.

During work:

- Correct wrong lines, preserve dated history, and keep unfinished work in one place: the roadmap's **Active Focus** section. Never delete a note merely because it is old.
- Put durable research and supporting citations in the appropriate corpus file. Show conclusions and decisions in chat so the owner does not have to inspect files to steer the work.
- Preserve existing relative and executable paths. Add a pointer or supersession note when authority changes rather than breaking code and documentation citations.
- Update maintained explanations affected by a change without copying their full inventory into orientation notes.

## Recording decisions

Record changed owner intent in [the public product decision record](../docs/src/content/docs/project/decisions.md), naming what it replaces. Update the maintained explanation and **Active Focus** only where affected.

[13-DELIVERY-PATTERN](13-DELIVERY-PATTERN.md) remains the canonical delivery-pattern guidance. [41-QUESTIONS-RESOLVED](41-QUESTIONS-RESOLVED.md) preserves the historical delivery and marking-governance register; its R16 onward identifiers are distinct from public product R16 and R17. Keep historical entries and their receipts intact and qualify the register when citing them.
