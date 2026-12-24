# cleanyfin docs

The maintained public documentation lives in `docs/src/content/docs/`. The [owner decisions](src/content/docs/project/decisions.md) control project intent. Check implementation status against the code. The site uses Astro and [Starlight](https://starlight.astro.build/).

## Run it

```bash
cd docs
bun run dev            # http://localhost:4321/cleanyfin/  (preflight auto-installs deps)
bun run dev:host       # bind 0.0.0.0 for LAN / Tailscale
bun run share:tailscale # phone-view over the tailnet (Level-0 raw port)
bun run build          # production build -> dist/
bun run preview        # serve the built output
bun run test:local     # headless Playwright smoke tests (build first)
```

The `preflight` step auto-installs dependencies and heals WSL↔Windows `node_modules` platform mismatches, so `bun run dev` works on a fresh checkout with no separate `bun install`.

## Deploy (GitHub Pages)

In **Settings → Pages**, select **GitHub Actions** as the source. The project site lives at `https://cybersader.github.io/cleanyfin/`.

- [ci.yml](../.github/workflows/ci.yml) builds the docs and runs Playwright smoke tests on pull requests and pushes to `main` that change `docs/**`.
- [deploy-docs.yml](../.github/workflows/deploy-docs.yml) builds the site and adds the latest release's Jellyfin catalog at [manifest.json](https://cybersader.github.io/cleanyfin/manifest.json) before deploying to Pages. It runs on pushes to `main` that change `docs/**`, `plugin/manifest.json`, `tools/release/build_manifest.py` or the deployment workflow itself. The [release workflow](../.github/workflows/release.yml) also dispatches a refresh after publishing packages. You can dispatch it manually.

## Conventions

- **Base path** is `/cleanyfin` (GitHub Pages project-site style).
- **Sidebar** auto-generates from the `vision/`, `design/`, `project/`, `research/` directories via each page's frontmatter `sidebar.order`.
- **Diagrams are ASCII** (portable, git-friendly) — no mermaid/browser render dependency, keeping the build fast and resilient.
- Obsidian callouts (`> [!note]`) and `[[wikilinks]]` are supported in markdown.
