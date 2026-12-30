# Cleanyfin Agent Guide

Start here: `docs/src/content/docs/start-here.md`. Unfinished work: "Active Focus" in `docs/src/content/docs/project/roadmap.md`.

## Key repository references

- **Four-stack build and CI checks:** See `CONTRIBUTING.md` for Go (`server/`), C#/.NET 9 & 10 (`plugin/`, `delivery/`, `tests/`), Web/Docs (`pwa/`, `docs/`), Kotlin Android TV (`tv-companion/`), and Python release tooling (`tools/release/`).
- **Architecture and workflows:** See `docs/src/content/docs/design/architecture.md`, `docs/src/content/docs/design/contribution-workflows.md`, and `docs/src/content/docs/design/tv-quick-mark.md`.
- **Recorded decisions and legal boundaries:** See `docs/src/content/docs/project/decisions.md` (including R01 metadata-only rule, R13/2026-10-08 cooperative-first sequencing with server-side enforcement retained longer term, R15 AGPL-3.0 code / CC0-1.0 data, R16 provisional local review audio previews of up to 15 seconds and review-page stills, both without storage, and R17 per-viewer profiles with routine per-movie unlocks deprioritized).

## Guardrails

- **Public repository:** Never commit private hostnames, LAN IP addresses, credentials, personal library titles, or household details.
- **Metadata only (R01):** Never transmit copyrighted audio, video, screenshots, or subtitle files to a Hub.
- **Keep unfinished work in one place:** Update "Active Focus" in `docs/src/content/docs/project/roadmap.md` rather than duplicating task lists in `.claude/FOCUS.md`.
