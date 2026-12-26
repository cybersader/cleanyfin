# Contributing to Cleanyfin

Fork and clone the repository, then follow the setup for the stack you are changing. These checks use synthetic data. The cross-language integration suite needs a disposable local Hub.

## Four-stack workspace map

Start each command in the directory specified below. The Go race detector requires a C compiler and cgo, even though the deployment binary builds without cgo.

| Stack / Directory | Language & Toolchain | Local verification commands |
| --- | --- | --- |
| **1. Go Hub & CLI (`server/`)** | [Go](https://go.dev/dl/) `1.27.5` (pinned in [`server/go.mod`](server/go.mod), CGo-free pure-Go SQLite) | In `server/`: `go mod verify` && `go vet ./...` && `CGO_ENABLED=0 go build -mod=readonly ./...` && `go test -race -count=1 ./...` |
| **2. C# Jellyfin Plugin & Core (`plugin/`, `delivery/`, `tests/`)** | [.NET SDK](https://dotnet.microsoft.com/download) `9.0.x` (Jellyfin `10.11`) and `10.0.x` (Jellyfin `12.4`) | In `plugin/`: `dotnet restore -p:JellyfinTarget=10.11` && `dotnet build -c Release --no-restore -p:JellyfinTarget=10.11` && `dotnet test ../tests/Plugin.Tests -c Release -p:JellyfinTarget=10.11` (and repeat with `-p:JellyfinTarget=12.4` on .NET 10) |
| **3. Web Marking, Standalone PWA & Docs (`plugin/Marking/Web/`, `pwa/`, `docs/`)** | [Bun](https://bun.sh/) and Node.js `>=22.12.0` (see [`docs/.nvmrc`](docs/.nvmrc)), plus Playwright Chromium for docs smoke tests | In `pwa/`: `bun install --frozen-lockfile && bun test && bun run build`<br>In `docs/`: `bun install --frozen-lockfile && bun run build && env -u TEST_URL CI=1 bun run test:local` |
| **4. Google TV / Android TV Companion (`tv-companion/`)** | JDK 21 (Temurin) and Android SDK (API 36) | In `tv-companion/`: `./gradlew testDebugUnitTest assembleDebug --stacktrace` |
| **Release Catalog Tooling (`tools/release/`)** | Python 3.11+ | From the repository root: `python3 -m unittest discover -s tools/release -v` |

Run the delivery, marking and word-tightener tests from the **repository root**:

```bash
dotnet test tests/Delivery.Contract.Tests --filter Category=Plan
dotnet test tests/Delivery.Contract.Tests --filter Category=Mpv
dotnet test tests/Delivery.Contract.Tests --filter Category=Eligibility
dotnet test tests/Delivery.Contract.Tests --filter Category=Edition
dotnet test tests/Marking.Contract.Tests --filter Category=Marking
python3 -m unittest discover -s tools/word-tightener -v
```

## Test the compiled plugin against a live Hub

Follow [live-hub-ci.yml](.github/workflows/live-hub-ci.yml) for the exact setup. Build `./cmd/api` in `server/` using Go, then run the Hub on loopback with a fresh SQLite database and a disposable test moderator public key in `CLEANYFIN_MODERATOR_KEYS`. Wait for `/readyz`. These tests write data and exercise permanent takedowns, so never point them at a shared or production Hub.

In the test shell, set `CLEANYFIN_LIVE_HUB_URL` to the local Hub base URL. Without it the live tests skip. The full moderation, catalog, auto-alignment and v2 calibration test also needs `CLEANYFIN_LIVE_HUB_MOD_SEED` set to the matching 32-byte test seed in hex. With both .NET SDKs installed, run from the **repository root**:

```bash
dotnet test tests/Plugin.Tests -p:JellyfinTarget=10.11 --filter Category=LiveHub
dotnet test tests/Plugin.Tests -p:JellyfinTarget=12.4 --filter Category=LiveHub
```

## Running tests in containers (no local Go or .NET install required)

If you prefer not to install Go or multiple .NET SDKs on your host, you can run these component checks via Docker from the repository root:

```bash
# Go Hub (go vet and race-detector test suite)
docker run --rm -v "$(pwd):/src" -w /src/server golang:1.27.5-trixie \
  bash -c 'export PATH=/usr/local/go/bin:$PATH; go vet ./... && go test -race -count=1 ./...'

# C# Plugin against Jellyfin 10.11 (.NET 9)
docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:9.0 \
  dotnet test tests/Plugin.Tests/Plugin.Tests.csproj -p:JellyfinTarget=10.11

# C# Plugin against Jellyfin 12.4 (.NET 10)
docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test tests/Plugin.Tests/Plugin.Tests.csproj -p:JellyfinTarget=12.4
```

From the repository root, `scripts/check.sh` runs a subset of CI. It omits the Go race detector, the second plugin target, `Category=Eligibility`, live Hub setup, Android builds and the Python suites. Run the relevant checks above as well:

```sh
sh scripts/check.sh
```

## Key engineering conventions

- **Metadata-only rule (R01):** Never add fields, endpoints, or uploads that transmit copyrighted video frames, audio clips, screenshots, or subtitle files to a Hub. Subtitle alignment runs locally. Signed calibrations share release fingerprints, durations and timing metadata, including v1 offsets or v2 affine and piecewise intervals. Never send subtitle text. The [provisional local audio preview (R16)](docs/src/content/docs/project/decisions.md) does not authorize broader audio decoding.
- **No external runtime CDN dependencies in UIs:** Both the plugin's built-in `/cleanyfin`, `/cleanyfin/review`, `/cleanyfin/profiles` and `/cleanyfin/tools` pages and the Go Hub's embedded Web UI (`server/web/`) ship zero external scripts, fonts, or stylesheets so they work cleanly on isolated LANs under strict Content Security Policies.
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

Push your branch to your fork and open a pull request against `main`. Path-scoped GitHub Actions workflows run automatically for each stack you touch (`server-ci.yml`, `plugin-ci.yml`, `live-hub-ci.yml`, `delivery-ci.yml`, `pwa-ci.yml`, `tv-companion-ci.yml`, `release-tools-ci.yml`, and `ci.yml`).
