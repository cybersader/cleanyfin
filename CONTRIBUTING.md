# Contributing to Cleanyfin

Fork and clone the repository, then follow the setup for the stack you are changing. Every CI check runs locally without a live Jellyfin server, external accounts, or private configuration.

## Four-stack workspace map

Cleanyfin is organized into four clean stacks plus documentation and release tooling:

| Stack / Directory | Language & Toolchain | CI verification commands (run from the component directory) |
| --- | --- | --- |
| **1. Go Hub & CLI (`server/`)** | [Go](https://go.dev/dl/) `1.27.5` (pinned in [`server/go.mod`](server/go.mod), CGo-free pure-Go SQLite) | `go mod verify` && `go vet ./...` && `CGO_ENABLED=0 go build -mod=readonly ./...` && `go test -race -count=1 ./...` |
| **2. C# Jellyfin Plugin & Core (`plugin/`, `delivery/`, `tests/`)** | [.NET SDK](https://dotnet.microsoft.com/download) `9.0.x` (Jellyfin `10.11`) and `10.0.x` (Jellyfin `12.4`) | `dotnet restore -p:JellyfinTarget=10.11` && `dotnet build -c Release --no-restore -p:JellyfinTarget=10.11` && `dotnet test ../tests/Plugin.Tests -c Release -p:JellyfinTarget=10.11` (and repeat with `-p:JellyfinTarget=12.4` on .NET 10) |
| **3. Web Marking, Standalone PWA & Docs (`plugin/Marking/Web/`, `pwa/`, `docs/`)** | [Bun](https://bun.sh/) and Node.js `>=22.12.0` (see [`docs/.nvmrc`](docs/.nvmrc)), plus Playwright Chromium for docs smoke tests | In `pwa/`: `bun install --frozen-lockfile && bun test && bun run build`<br>In `docs/`: `bun install --frozen-lockfile && bun run build && env -u TEST_URL CI=1 bun run test:local` |
| **4. Google TV / Android TV Companion (`tv-companion/`)** | JDK 21 (Temurin) and Android SDK (API 36) | `./gradlew testDebugUnitTest assembleDebug --stacktrace` |
| **Release Catalog Tooling (`tools/release/`)** | Python 3.11+ | `python3 -m unittest discover -s tools/release -v` |

Additional contract test suites under `tests/`:

- `tests/Delivery.Contract.Tests/`: `dotnet test --filter Category=Plan`, `Category=Mpv`, and `Category=Edition`
- `tests/Marking.Contract.Tests/`: `dotnet test --filter Category=Marking`

## Running tests in containers (no local Go or .NET install required)

If you prefer not to install Go or multiple .NET SDKs on your host, you can run the exact CI toolchains via Docker from the repository root:

```bash
# Go Hub (gofmt, go vet, and race-detector test suite)
docker run --rm -v "$(pwd):/src" -w /src/server golang:1.27.5-trixie \
  bash -c 'export PATH=/usr/local/go/bin:$PATH; go vet ./... && go test -race -count=1 ./...'

# C# Plugin against Jellyfin 10.11 (.NET 9)
docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:9.0 \
  dotnet test tests/Plugin.Tests/Plugin.Tests.csproj -p:JellyfinTarget=10.11

# C# Plugin against Jellyfin 12.4 (.NET 10)
docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test tests/Plugin.Tests/Plugin.Tests.csproj -p:JellyfinTarget=12.4
```

On a machine with all host toolchains installed, you can also run the combined script from the repository root:

```sh
sh scripts/check.sh
```

## Key engineering conventions

- **Metadata-only rule (R01):** Never add fields, endpoints, or uploads that transmit copyrighted video frames, audio clips, screenshots, or subtitle files to a Hub. Local subtitle alignment (`SubtitleAlignment.cs`) runs strictly inside the household's Jellyfin server and sends only release fingerprints and integer millisecond offsets.
- **No external runtime CDN dependencies in UIs:** Both the plugin's built-in `/cleanyfin` and `/cleanyfin/review` pages and the Go Hub's embedded Web UI (`server/web/`) ship zero external scripts, fonts, or stylesheets so they work cleanly on isolated LANs under strict Content Security Policies.
- **Zero-trust client boundaries:** Plugin Hub writes require a real signed-in Jellyfin user (API keys are refused with `403 NotAPerson`), and multi-URL `ApiBaseUrl` configurations send writes strictly to the primary Hub URL while failing over read lookups across configured mirrors.
- **Data licensing:** Only contribute sample data or community segment datasets that can be dedicated to the public domain under [`DATA-LICENSE`](DATA-LICENSE) (`CC0-1.0`).

## Docs preview and smoke tests

The docs smoke test clears `TEST_URL` and sets `CI=1` so it always previews your local `docs/dist/` build rather than reusing another checkout. First-time setup requires Playwright's Chromium binary:

```bash
cd docs
bun install --frozen-lockfile
bunx playwright install --with-deps chromium
bun run build
env -u TEST_URL CI=1 bun run test:local
```

Push your branch to your fork and open a pull request against `main`. Path-scoped GitHub Actions workflows run automatically for each stack you touch (`server-ci.yml`, `plugin-ci.yml`, `delivery-ci.yml`, `pwa-ci.yml`, `tv-companion-ci.yml`, `release-tools-ci.yml`, and `ci.yml`).
