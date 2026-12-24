# Documentation style guide

Write complete, natural sentences that explain literal cause and effect. Lead with the outcome, then provide the evidence and limitations needed to check it.

## Scope and authority

Use [the orientation index](00-INDEX.md) to find each topic's maintained page. Owner decisions in [the public product decision record](../docs/src/content/docs/project/decisions.md) control intent; code and verified artifacts establish implementation status. [The docs source](../docs/src/content/docs/) holds maintained explanations, and the roadmap's [Active Focus](../docs/src/content/docs/project/roadmap.md) is the sole unfinished-work list.

[The working corpus](../knowledge-base/01-working/) holds dated research, proposals, and evidence with their own limits. `.claude/` supplies orientation, preserved delivery-pattern guidance, and historical decision records. Do not turn a pointer into another release inventory or task list.

## Length and structure

- Keep orientation concise. Link to the maintained explanation rather than repeating it.
- Make research thorough enough to reproduce or challenge a finding. Retain relevant sources, dates, versions, methods, and limitations without repeating the same conclusion in every section.
- Begin longer studies with two to four sentences stating the answer and its scope, then separate findings, supporting detail, and sources.
- Label source snapshots, proposals, measured evidence, and living guides explicitly. An old source study is not a live compatibility matrix.
- Distinguish owner decisions from proposals and implementation from verification. State what a measurement proves and what remains unmeasured.

## Naming and formatting

- Preserve the numbered `.claude/NN-TOPIC.md` paths and existing cited paths.
- Use descriptive lowercase-kebab names for new research files, with a date when it helps establish scope.
- Link related documents with relative paths. Keep headings stable where code or docs cite them.
- Use tables for comparisons and code blocks for actual code, schemas, or commands. Ordinary technical prose does not need a code block.
- Use diagrams only when they clarify a relationship better than sentences do.
- Never use middle-dot separators. Use commas, words, or separate lines.

## Honesty and preservation

Cite primary sources where possible and separate fact, inference, and recommendation. Correct wrong guidance, preserve dated history, and add clear supersession notes rather than deleting files for their age. Metadata-only design and a license choice do not establish legal clearance.
