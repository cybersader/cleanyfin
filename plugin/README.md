# Jellyfin.Plugin.Cleanyfin

The plugin lets households mark scenes, review them and apply skips through Jellyfin's native Media Segments. It can also read community filters and share metadata with a Hub. This guide covers `main`; [v0.2.0](https://github.com/cybersader/cleanyfin/releases/tag/v0.2.0) predates per-viewer profiles, live muting, the catalog and v2 calibrations.

## Install

In **Jellyfin Dashboard → Plugins → Repositories**, add `https://cybersader.github.io/cleanyfin/manifest.json`, install **Cleanyfin** and restart Jellyfin. [manifest.json](manifest.json) declares both supported ABIs. The [release workflow](../.github/workflows/release.yml) builds separate packages for each and the [Pages workflow](../.github/workflows/deploy-docs.yml) publishes the release catalog. The older [build.yaml](build.yaml) still targets only 10.11.

In plugin settings, clear **cleanyfin hub URLs (optional)** for household-only use, or list a writable primary followed by fallback mirrors. Enable skipping **Commercial** segments in the player. See [household marking](#household-marking-slice-2) for the pages served by Jellyfin.

## Build

Choose one Jellyfin line per build with the `JellyfinTarget` project property:

| `-p:JellyfinTarget=` | Jellyfin.Controller | Framework | SDK image | Lab result |
|---|---|---|---|---|
| `10.11` (default) | 10.11.11 | `net9.0` | `mcr.microsoft.com/dotnet/sdk:9.0` | all six `check-plugin.py` cases pass on 10.11.11 (2026-11-25) |
| `12.4` | 12.4.0 | `net10.0` | `mcr.microsoft.com/dotnet/sdk:10.0` | all six `check-plugin.py` cases pass on 12.4.0 (2026-11-25) |

A build for one line refuses the lab gate on any other server version. Player evidence is limited to the exact tuples in `delivery/evidence/register-v1.json`; the desktop mpv rows do not qualify TV or Wholphin playback.

From the **repository root**, mount both the plugin and its delivery-library reference:

```bash
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:9.0 dotnet build plugin -c Release
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet build plugin -c Release -p:JellyfinTarget=12.4
```

Or with a local SDK: `dotnet build plugin -c Release`. Package `Jellyfin.Plugin.Cleanyfin.dll`, `Cleanyfin.Delivery.dll` and `Cleanyfin.Marking.dll` from `plugin/bin/Release/net9.0/` (or `net10.0/` for 12.4). The [disposable authenticated-handoff spike](../tools/playback-lab/README.md#authenticated-cut-list-handoff-disposable-lab-only) is disabled by default; it does not change ordinary playback.

### Per-viewer playback shelves (disposable 10.11.11 / 12.4.0 lab only)

A shelf is a separate Jellyfin home-video library. **Library access controls browsing; enrollment controls Play.** A new account with “access all libraries” sees the shelves and neutral sample titles. It receives no playable source or grant unless its own profile, device, native session, shelf and original are authorized. To hide another shelf, an administrator must set the viewer's explicit library list. The plugin never changes that list. Someone with ordinary access can still choose the original in its own library.

There is no settings UI or upstream fetch for shelves. In the lab, under Jellyfin's **plugin configurations directory** (`/config/plugins/configurations` in the pinned image), use `cleanyfin-shelves-v1/`:

| Operator input | Meaning |
|---|---|
| `snapshots/<original-item-id>.json` | Strict accepted snapshot v1. Bind the native server ID, item and media-source ID, full SHA-256, length, duration and reviewed presentation clock. Every annotation includes its semantic content digest. |
| `profiles/<viewer-id>/policy.json` | Strict private policy v1 for this viewer; `profileRef` must equal the lowercase, 32-hex native viewer ID. A selected required mute or no applicable cuts means **no offer**. |
| `profiles/<viewer-id>/device.txt` | Exact enrolled Jellyfin device ID, plain text. Not a login token. |
| `profiles/<viewer-id>/evidence-device.txt` | Lab declaration: app build SHA-256 and exact output mode, one per line. See the [evidence gate](../delivery/README.md#evidence-register). |
| `evidence-register-v1.json` | Reviewed register installed from `delivery/evidence/register-v1.json`, with rows for the exact deployed build and player tuple. Missing, invalid or out-of-build evidence means no filtered offer. |

Schemas and examples are in `delivery/schema/` and `tests/Delivery.Contract.Tests/Fixtures/`. Write documents to a temporary sibling, then rename. Disable delivery while staging a change that must span multiple files atomically. Only the trusted operator and plugin should write this private tree. Set `LabOrigin` to the lab's loopback origin and base path, pin `LabSourceSha256` to the synthetic fixture, set `EnableAuthRangeLab=true`, and leave `EnableProductionEligibility=false` and `EnableLegacyRangeFixture=false`. The latter is a mutually exclusive, fixed-plan **diagnostic**, not another way to open a shelf. The lab allows up to eight profiles and eight snapshots. Do not enable this on a household server.

The plugin creates native shelves and writes only inert `.strm` locators in `shelves/`; the private `inventory.json` binds each opaque locator to its original, profile, input generation, and timeline. On startup and approximately every four seconds it reconciles local inputs. An administrator can also `POST /Cleanyfin/lab/reconcile`. A changed cut set gets a **new item**, unwatched at zero. Renewing a grant for the same timeline does not reset resume. No state is mirrored to the original. When Play or either grant leg encounters stale inputs it refuses immediately, without waiting for a catalogue scan. Already buffered bytes cannot be recalled.

**Supported source bounds for this experiment:** individual operator-controlled, read-only Linux `.mp4` file mounts under `/fixture-library/`, at most 64 MiB each; no host writer during verification or serving. Read-only directory mounts and mutable household movies are refused, not treated as immutable by pathname. On a new mount/inode/ctime/size version the plugin probes actual duration, track types and presentation origin with the pinned image's ffprobe and hashes the full file. The two tested clock anchors are required. For that verified MP4, the native source may describe the same container family by an alias such as `mov`, or by the FFmpeg comma list, and the device may advertise any member. This does not admit other formats, codecs, or bytes; native DirectPlay and the exact evidence tuple are still required. Ordinary serving remains Jellyfin's native static route. This is not protection against a malicious host writer or a hardware playback certification.

**What a viewer will not get:** no chapters (reject embedded chapters and set mpv `!no_chapters`), no trickplay, images, extras or scrub previews from the original (no copied metadata or extraction), no external subtitles and no alternate audio (reject nonmatching physical streams and sidecars; only H.264 + one AAC track). Native pointer image, trickplay-image and download routes are withheld. Titles are deliberately neutral, not a promise about the movie. External captions, downloads/offline use, arbitrary clients and remux/transcode retries are unsupported.

**Removal:** turn `EnableAuthRangeLab` and `EnableProductionEligibility` off, then as administrator `POST /Cleanyfin/lab/cleanup`. This drops inventory and matching owned files, not inputs, foreign files or the original library. Empty native shelf libraries can be removed in Jellyfin. Removing the plugin first leaves inert locator files, never a path to the original. Restore the plugin with the flag off to use its cleanup action. See [the disposable runner](../tools/playback-lab/README.md#per-viewer-shelf-lifecycle) and the [upkeep ledger](../.claude/32-UPKEEP-LEDGER.md).

## Household marking (slice 2)

Use these pages on your Jellyfin server. They share Jellyfin's origin and need no extra CORS configuration or second server.

References to R16 through R24 in the household marking and delivery notes below use the [historical delivery and marking register](../.claude/41-QUESTIONS-RESOLVED.md). The [public decision log](../docs/src/content/docs/project/decisions.md) uses R16 for local review audio previews and R17 for per-viewer profiles and the decision to deprioritize routine unlocks.

| Page | Who | What it does |
|---|---|---|
| `/cleanyfin` or `/Cleanyfin/marking/capture` | anyone signed in, on a phone | **Mark**, **Start/End** and four quick categories while the TV plays. Each press becomes a [capture-v1](../delivery/schema/capture-v1.schema.json) and is sent at once. The browser keeps an IndexedDB outbox; a press made offline is sent when the network returns, and leaves the outbox only when the server has it. Position is read from `GET /Sessions` for the signed-in person's own playback; the TV is not paused (R18). |
| `/cleanyfin/review` or `/Cleanyfin/marking/review` | markers and reviewers, on a phone or computer | Lists the movies with presses, the most recent first, then the scenes of one movie. Opening a scene plays the original through Jellyfin's ordinary static stream, or Jellyfin's own converted stream where the browser cannot play the file (Safari with a Matroska file, for example), above a trimmer: two handles that snap to camera cuts, **Find the scene**, **Preview skip**, what it is, how strong, and skip or mute. **Approve and next** saves the exact values and accepts that revision; **Not this one** rejects it, or withdraws it if it was approved, and can be undone; **Turn on approved skips** publishes. If neither plays, trimming still works with the 15-second sound preview. |
| `/cleanyfin/tools` or `/Cleanyfin/marking/tools` | markers and reviewers, on a computer | **Editor:** an item's captures and marks, one-frame (`,` `.`) and 100 ms (`[` `]`) steps, the first and last affected frame (`I`, `O`), category (`1`–`9`), severity (`S`), action, propose (`Enter`), accept (`A`, reviewers) and publish. **Subtitles**, **Import and export**, **Community** and **Settings** (scene finder and test playback) are separate sections of the same page. |
| `/cleanyfin/profiles` or `/Cleanyfin/marking/profiles` | signed-in viewers and household admins | Viewers can see their effective rules. Admins can assign **Kids**, **Teens**, **Adults (Unfiltered)** or custom rules per account, set a household default and enable optional Jellyfin parental-rating fallback. Select **Save profile settings** and start playback again. |

Sign-in is Jellyfin's own `AuthenticateByName`. The API under `/Cleanyfin/marking/` (`me`, `captures`, `items`, `items/{id}`, `marks`, `marks/{ref}` + `accept` / `reject` / `withdraw`, `items/{id}/publish`, `edge-finder/settings`, `items/{id}/find-edges/plan`, `items/{id}/find-edges`, `audit`, `timing`) runs every call as the authenticated Jellyfin user, read through `IAuthorizationContext` under Jellyfin's `[Authorize]`. Request bodies carry values only (strict, closed: `MarkingRequests` in `Cleanyfin.Marking`); a body naming an actor, author or state is refused, and API keys are refused because they name no person. Every role check is server-side in `MarkingService`.

**Roles.** With no governance file, Jellyfin administrators are `admin` + `reviewer` and everyone else is a `viewer`, who may flag a moment (a capture) and nothing more. Once `cleanyfin-marking-v1/governance.json` ([household-governance-v1](../delivery/schema/household-governance-v1.schema.json)) exists it is authoritative: members by `jf:user:<32-hex Jellyfin user id>`, roles, profiles and `selfApproval` (R17; `false` requires a second reviewer). A decision can carry what the caller saw, which only ever makes the server refuse with `StaleRevision`: `expectedState` when editing a mark (rejecting or withdrawing keeps the revision, so the revision alone does not show it), and `knownMarks` and `expectedBindingRev` when making a mark from a press. Accepting a mark on the current file also withdraws the mark it stands in for on a file since replaced: the one named in `replaces`, or the press's only mark on an old file. When a press has several, none is withdrawn unless named. A `suggester` (a household compute service signed in as its own Jellyfin user) may add `service` captures only.

**Test filtering (R24).** Off by default. A signed-in household admin can toggle it under **Settings** in Tools; viewers can read the current setting and the five seam measures for each reported layout. A matched test offer requires an indexed “Test filtering” notice and carries the same label on its projected media source. Turning it off refuses new test offers and invalidates test capabilities on their next request; bytes already delivered cannot be recalled. The [supplemental register](../delivery/README.md#r24-optional-test-playback-not-full-eligibility) is empty. Switching on does **not** enable Dolby playback today, remove the lab-only output-mode restriction or change household marking. Do not enable the synthetic lab flags on a household server.

**Storage.** Under Jellyfin's plugin configurations folder (`/config/plugins/configurations` in the official image), beside the shelves and outside the versioned install folder: `cleanyfin-marking-v1/` holds `captures.jsonl`, `marks.jsonl`, the hash-chained `audit.jsonl` and `audit.head` (count and digest of the newest line, so dropping the newest lines is evident too), plus the optional `governance.json`, `taxonomy.json`, `review-timing-v1.json`, and the separate edge-finder files (`edge-finder-settings-v1.json`, owner-only `edge-finder-pictures-v1.key`, and append-only `edge-finder-audit.jsonl`). The store is reopened and re-verified on every request; an edited, removed or truncated line, or a capture or mark line with no audit event (`UnauditedCapture` / `UnauditedMark`, with the line number), refuses every call (`409`) until it is restored. Each audit event is written before the capture or mark it records, so an I/O failure never leaves an unaudited line behind. No link is allowed at or below a plugin-owned folder (`cleanyfin-marking-v1/`, `cleanyfin-shelves-v1/`; the marking store answers `409 LinkInStore`); the configurations folder and its parents are the operator's, so a data directory moved to another disk behind a symlink works. Back up by copying the folder. This detects accidents; it is not protection against whoever controls the disk.

**Publishing** writes `cleanyfin-shelves-v1/snapshots/<item>.json`, the file the shelf resolver already reads; nothing downstream knows marking exists. A mark is bound to one **edition** of the file: the full SHA-256 of its bytes plus the stream layout ffprobe reads from them (`bind:<item>:<edition digest>`; [design](../knowledge-base/01-working/marking-foundation-2026-11-24/02-household-file-binding.md)).

**Household file check.** Any local, single-file video in a library can be bound. The first use queues one background job that probes and hashes the whole file (one file at a time, below-normal priority; set `EditionHashBytesPerSecond` in the plugin configuration to pace it on a busy NAS). Until it finishes, drafting, publishing and filtered playback refuse with `VerificationPending` and the review and tools pages show progress; nothing waits on the hash. The result is kept in `cleanyfin-editions-v1/<item>.json` ([edition-record-v1](../delivery/schema/edition-record-v1.schema.json)), valid only while the file's inode, size, mtime and ctime are exactly as hashed. Every use re-checks those signals; any change refuses at once and re-hashes. The same bytes and layout give the same binding back (a touch); different ones are a new edition: the filtered item is withdrawn, earlier marks are shown as "FILE CHANGED, review again" in Tools and go back to **To check** on the review page, and publishing refuses (`FileChanged`) until each is withdrawn or rejected. Marks are never moved to a new file: approving such a scene on the review page places a new mark on the new file, and accepting that mark withdraws the old one. Not bindable: `.strm`/remote items, stacked parts, alternate versions, external audio files, and files whose streams do not start on one exact millisecond clock (`UnsupportedSourceClock`). The lab's pinned fixture goes through the same rule with a stricter verifier (`PinnedAsset`).

**Browser timing.** After file verification, standard browser timing lets you refine captures and propose `skip`, `mute` and `mark` actions. Only a measured browser can propose `cut`, and only in Tools. For exact boundaries, `review-timing-v1.json` must have a passing row for the browser engine, major version, platform, headless mode and frame rate. Tools checks the presented frame with `requestVideoFrameCallback`, rounds the first affected frame's start down to milliseconds and rounds the next frame after the last affected frame up. A timing fault switches Tools back to standard timing. The review page always uses standard timing.

**Local audio preview (public R16).** A signed-in user with marking permission and access to the item can request `GET /Cleanyfin/marking/items/{itemId}/audio-preview?startMs=...&endMs=...`. FFmpeg decodes up to 15 seconds into an in-memory WAV, served with `Cache-Control: no-store`. This provisional household review feature writes no file. Broader audio decoding, including acoustic alignment and word tightening, still requires testing and explicit approval. Never send media or subtitle text to a Hub or create a fixed edited copy.

**Scene finder (public R20, called the edge finder in the API).** Markers can request `GET /Cleanyfin/marking/items/{itemId}/find-edges/plan` and `POST /Cleanyfin/marking/items/{itemId}/find-edges` to suggest start and end timestamps on camera cuts around a saved press without saving any mark. Each returned shot says whether it begins on a camera cut (`cutStart`); the review page snaps its handles to those. With no picture model configured (or for non-picture categories), the server returns nearby local camera cuts only. Administrators configure the optional OpenAI-compatible picture model via `GET`/`PUT /Cleanyfin/marking/edge-finder/settings` (API keys live in owner-only `edge-finder-pictures-v1.key` and are never returned). Addresses are classified from resolved IPs with DNS-pinned connections, redirects and environment proxies disabled, plain HTTP with a key refused outside the home, and outside searches gated by the configured rule (`never` default, `ask`, or `always`) and logged to `edge-finder-audit.jsonl`.

Captures on filtered items still return `FilteredItemNotSupported`. The experimental shelf delivery path requires measured playback evidence for the stream layout even when the file is already bound.

## How it works

`CleanyfinSegmentProvider` implements `IMediaSegmentProvider`. During a scan it combines published household marks with eligible Hub results. It indexes skips and mutes by item, category and severity. A `mark` is annotation-only. Native skips must fit within the known runtime and may span at most 10 minutes and 20% of that runtime. The server's **Categories to filter** setting restricts both skips and mutes.

**Hub lookups and writes.** `ApiBaseUrl` accepts up to five comma-separated URLs. Segment reads try them in order on network failures, timeouts or 5xx responses. Signed writes go only to the first URL. The provider computes an OpenSubtitles moviehash (`osh:`) from file size and the first and last 64 KiB, falling back to `jf:` plus the item ID if needed. For ordinary reads it sends the first five hex characters of `SHA-256(fingerprint)` to `GET /api/v1/segments/hash/{prefix}` and matches the bucket locally. Small buckets can still identify a release. Explicit submissions disclose the exact release identifiers.

**Curator preferences.** Subscribe to up to ten handles or key IDs. Among overlapping Hub spans for the same category and action, locked endorsements take precedence over ordinary endorsements, which take precedence over unendorsed spans. Enable **Only use hub segments endorsed by subscribed curators** to exclude the latter. Hubs see the curator list. Household marks remain independent of these preferences.

**Household marks first.** Before the hub, the provider reads the household's own
published snapshot (`snapshots/<itemId>.json` in the plugin's shelf folder, written by
`POST /Cleanyfin/marking/items/{itemId}/publish`). It is used only when its exact bytes
hash to the digest of a `snapshot.publish` event on the verified household audit chain
(not followed by `snapshot.publish-failed`), it names that event's revision and this
item, it has not expired, and the file's size still matches; otherwise no household
segments are emitted (a digest mismatch is logged as a warning). Its `skip` and `cut`
marks pass the same bounds and category filter and become native skips. The provider
indexes `mute` separately for live muting. Hub segments with an identical span are not emitted twice.

**Segment type.** Jellyfin has no content-filter segment type, so skips borrow the one
chosen in **Segment type for skips**: `Commercial` (default), `Intro`, `Outro`, `Preview`,
`Recap` or `Unknown`; anything else falls back to `Commercial`. Wholphin ignores
`Unknown`, so it is opt-in only. Turn on the matching skip setting in the player (for
the default, Wholphin's "Skip Commercials"). Native segments are best-effort cooperative
skips: the player decides, and Wholphin polls about every 500 ms, so a moment can show
before the jump. They are not the exact-cut path.

**Household only.** A blank hub URL means no hub lookup and no hub submission
(`POST /Cleanyfin/Segments` answers `409 HubNotConfigured`).

**Per-viewer skips and mutes.** Jellyfin scans segments per item, independently of the viewer. After Jellyfin authorizes `GET /MediaSegments/{itemId}`, `MediaSegmentsActionFilter` filters the response against the signed-in viewer's category and severity rules and sets `Cache-Control: private, no-store`. Unmatched segments from other providers pass through. Jellyfin supplies no provider ID, so identical start, end and type values share a rule.

With **Enable Jellyfin Web player controls and live profanity muting** on, `osd.js` fetches `GET /Cleanyfin/marking/items/{itemId}/mutes` and mutes the video during the viewer's selected spans. The [experimental TV companion](../tv-companion/README.md) uses those spans and the millisecond clock at `GET /Cleanyfin/marking/tv-clock?deviceName=...` for the signed-in user's matching session.

**Private Movie Catalog.** Tools (`/cleanyfin/tools`) downloads the entire public `GET /api/v1/catalog` index, caches it for 15 minutes and revalidates with `If-None-Match` and the Hub's ETag. It matches title IDs locally. Explicitly publishing a title link via `POST /api/v1/releases/title` discloses the exact fingerprint and external ID.

**Cross-copy timing.** In Tools (`/cleanyfin/tools`), compare two subtitle tracks or choose **Auto-align** to compare local subtitle profanity cue times with approved Hub profanity spans without supplying a second SRT. Preview the mapped and withheld segments before submitting. A signed calibration shares both fingerprints, runtimes and timing metadata. Subtitle text stays local. Version 1 represents a constant offset. Version 2 supports a speed and offset adjustment (affine) or separate mappings for different intervals (piecewise).

With **Use hub release calibration offsets** enabled and no direct match, the provider checks both `/api/v1/calibrations/v2/hash/{prefix}` and `/api/v1/calibrations/hash/{prefix}`. It gathers target prefixes across both buckets before selecting the local match, with a combined cap of eight. It prefers approved v2 maps, checks runtimes and withholds conflicting or unsafe mappings. A mapped span still has to pass normal playback bounds.

**Publish refresh.** After a publish, the marking API asks Jellyfin to re-run the segment
providers for that one video with `forceOverwrite: false`, so other providers' segments
(Intro Skipper) are never wiped. The reply adds `emittedSkipSegments`, `emittedMutes`, `notes`, `segmentType` and
`segmentsRefreshed`; a failed refresh leaves the publish in place.

**Subtitle profanity scan & MCF/EDL interop.** Inside `/cleanyfin/tools`, markers can search
any visible movie or episode in the Jellyfin library (`GET /Cleanyfin/marking/library`), scan
external or embedded text subtitle tracks via Jellyfin's `ISubtitleEncoder` (or load a local
`.srt`/`.vtt` for bitmap PGS rips) with `POST /Cleanyfin/marking/items/{itemId}/subtitle-scan`,
and import or export upstream MovieContentFilter 1.1.0 `.mcf` (WebVTT) and Kodi/MPlayer `.edl` filter lists
(`import-preview`, `import-marks`, `export`). Subtitle dialogue text stays strictly ephemeral
in the browser preview and is never written to marks or snapshots (R01); every imported or
subtitle-derived mark starts in `proposed`, refuses `cut`, and requires explicit human
acceptance and publish before emitting native segments. Sharing is separate from publishing locally.

**Share to a Hub.** Reviewers must confirm that they can dedicate the selected data under CC0-1.0 (`cc0: true`) before `POST /Cleanyfin/marking/items/{itemId}/share-hub`. The plugin excludes `external-import` marks and reports their count in `excludedExternal`. It strips custom household labels, maps `cut` to `skip` and signs batches of up to 100 accepted marks with the reviewer's Ed25519 key for `POST /api/v1/segments/batch`. It falls back to sequential submissions for older Hubs and stops on read-only or rate-limit responses.

**On-TV quick-mark & TV-to-phone handoff.** `POST /Cleanyfin/marking/quick-capture`
resolves the signed-in user's active TV playback session server-side (refusing
ambiguous or stale sessions without guessing), stores a deterministic 2-second
deduplicated `capture-v1` (`surface: "hotkey"`), and optionally sets a 3-minute
per-user handoff intent (`GET` / `DELETE /Cleanyfin/marking/handoff`). Opening
`/cleanyfin` or `/cleanyfin/review` on a phone within 3 minutes shows a
nonblocking banner. On the review page it opens that scene in the trimmer; in
Tools it opens the editor with 4 seconds of pre-roll. See the [TV quick-mark guide](../docs/src/content/docs/design/tv-quick-mark.md) for Home Assistant automation and the [TV companion](../tv-companion/README.md) for remote setup.

For an offline subtitle-only workflow, see the [word tightener](../tools/word-tightener/README.md).

The plugin also exposes `GET /Cleanyfin/Fingerprint?itemId=...` so the marking
PWA can resolve the same fingerprint (the browser can't read file bytes).

For the write path, `POST /Cleanyfin/Segments` accepts a mark
(`{ itemId, startMs, endMs, category, severity, action }`),
resolves the item's fingerprint + duration server-side, and **forwards** it to
`POST /api/v1/segments` on the primary Hub for moderation,
relaying that API's status and JSON body back to the caller as `application/json`
(a non-JSON or 5xx reply becomes `{"error":"UpstreamInvalid"}`; a network failure
`{"error":"UpstreamUnavailable"}`).

**Signed writes.** Every forwarded mark is signed with `cleanyfin-request-v1`
(Ed25519, the hub's scheme in `server/internal/signing`): the body is serialized
once, those exact bytes are signed for `POST /api/v1/segments` (the hub route, never
a reverse-proxy prefix) and sent with `X-Cleanyfin-Key`, `-Timestamp`, `-Nonce` and
`-Signature`. Each Jellyfin user signs as their **own** key, and the body's
`submitterId` is that key's id (`ed25519:` + 32 hex); a `submitterId` sent to the
plugin is ignored, and the old free-text **Submitter id** setting is no longer used
(kept only so older configuration still loads).

- **Keys.** One 32-byte installation secret lives in
  `<plugin configurations>/cleanyfin-hub-key-v1/install-secret` (directory 0700,
  file 0600, created atomically on first use, never through a symlink). It is not in
  the plugin configuration XML, which Jellyfin serves to the dashboard. A user's seed
  is `HMAC-SHA256(secret, "cleanyfin-hub-key-v1:" + userId)`, so keys are stable per
  user, distinct between users and unlinkable across servers. Back the file up with
  the server: losing it retires every user's key id (past submissions keep theirs).
  A missing or malformed secret answers `{"error":"SigningKeyUnavailable"}` (500);
  a malformed one is never silently replaced.
- **Who am I on the hub.** `GET /Cleanyfin/SigningIdentity` returns the signed-in
  person's `{ "keyId": "ed25519:…", "publicKey": "<base64>" }` (an API key gets 403),
  so a moderator can look the key up or set its trust with `hubctl`.
- **The signer** is a self-contained RFC 8032 implementation
  (`plugin/Signing/Ed25519.cs`, no native library or extra DLL), pinned by the RFC
  8032 test vectors and a golden request signed by the Go reference
  (`tests/Plugin.Tests/SigningTests.cs`). With `CLEANYFIN_LIVE_HUB_URL` pointing at a
  running hub, `LiveHubTests` submits a real mark and checks that a replay and a
  tampered body are refused (skipped otherwise).

The fingerprint and submission routes need a signed-in user (an API key gets 403) and only resolve items that
user can see (the user-scoped lookup plus `IsVisibleStandalone`, as household marking
does), so a restricted profile gets the same 404 for a hidden title as for a missing one. This keeps writes keyed
on the same fingerprint the provider later queries (R04).

## Playback limits

Native skips and live mutes are cooperative and bypassable. A player can ignore Media Segments, disable the Web controls or play the original file. Timing depends on the client and audio output. Profiles choose which filters to offer; they do not restrict access to the original. Use Jellyfin library permissions to control access.
