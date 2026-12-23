---
title: On-TV Quick-Mark & Phone Handoff
description: Mark moments from your TV remote or Jellyfin Web player without forking Wholphin, then jump straight into the Review editor on your phone.
---

Cleanyfin keeps stock Jellyfin TV players (such as Google Play Wholphin and Jellyfin for Android TV) untouched while letting you mark a scene from the couch and optionally continue editing on your phone.

## Platform Compatibility Matrix

Cleanyfin focuses on maintainable paths instead of per-remote databases or forked media players:

| Platform | Best-effort auto-skip playback | Phone marking (`/cleanyfin`) | Direct in-session marking | Notes |
| --- | --- | --- | --- | --- |
| **Android TV / Google TV (Android 9+)** (onn. 4K / 4K Pro, Shield, Chromecast, Sony/TCL/Hisense, Fire TV) | Yes (via Jellyfin Media Segments, for example Wholphin) | Yes | **Yes** (`Cleanyfin Quick-Mark` companion APK) | Uses Android TV Accessibility key filtering with a focusable Quick-Mark drawer (plus offline QR code) or silent corner toast; never forks Wholphin |
| **Desktop & Mobile Web** | Yes (Jellyfin Web Media Segments) | Yes | **Yes** (built-in Web OSD button, `Shift+M`, `Shift+S`) | Injected in memory by `WebOsdPipeline.cs` with zero disk edits (compatible with `FileTransformation`) |
| **Apple TV (tvOS), Roku, LG webOS, Samsung Tizen** | Depends on client Media Segments support | **Yes** (works with any Jellyfin client) | Via Home Assistant `rest_command` | Platforms restrict background key interception over third-party apps |

## Android TV / Google TV Companion (`tv-companion/`)

The companion app (**Cleanyfin Quick-Mark**) in `tv-companion/` gives Android TV and Google TV households a zero-Home-Assistant remote workflow:

- **Revocable per-user sign-in:** Authenticates via Jellyfin **Quick Connect** and encrypts the user access token in hardware-backed **Android Keystore (AES-256-GCM)**, bound to your server URL (never an API key, with Android backups disabled).
- **Minimal background listener:** Uses an Android TV `AccessibilityService` with `canRetrieveWindowContent="false"` (never reads screen content) to catch one unused remote button (such as **Star**, **Free TV / Guide**, or an unused streaming-app button) while protecting essential navigation, playback, power, volume, and controller keys.
- **Two trigger modes:**
  - **Quick-Mark Menu (default):** Pressing your bound remote button opens a quiet side drawer right over video playback where you can stamp a moment, start or end a scene span, pick a quick tag, or scan an offline ISO/IEC 18004 QR code that opens `<serverUrl>/cleanyfin` on your phone with a 3-minute handoff pre-armed.
  - **Silent Instant Mark:** Single press marks quietly (`mode: "mark"`, showing a discreet 1.5-second upper-right `✓ Marked` pill only after server acknowledgement). Long press (0.7 seconds) marks and arms the 3-minute **Edit on phone** handoff (`mode: "both"`).
- **One-time setup:** The setup screen provides a unified server bar with `http://` and `https://` protocol toggles, D-pad-friendly focus pills, and an **All Set** banner with one-click launch buttons back to **Wholphin** or **Jellyfin**.

### Installing on Android TV / Google TV

Download the release APK from [GitHub Releases](https://github.com/cybersader/cleanyfin/releases) or build locally from `tv-companion/` and sideload via ADB (Google TV 12+ supports Wireless debugging pairing):

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## Jellyfin Web In-Player OSD

When **In-player Web OSD marking** is enabled in Cleanyfin plugin settings (on by default), Jellyfin Web automatically gains a discreet Cleanyfin button inside the video player bar:

- **`Shift+M`** stamps an instant capture at the current playback time.
- **`Shift+S`** toggles a scene span (first press marks the start; second press closes the span).
- The overlay syncs with the server clock, reuses your active Jellyfin Web session credentials, and works inside fullscreen playback without touching any files on disk.

## How Server-Side Quick-Capture & Phone Handoff Work

1. **Server-side quick-capture (`POST /Cleanyfin/marking/quick-capture`):**
   - Authenticated as a real Jellyfin user (API keys are refused with `403 NotAPerson`).
   - Reads the signed-in user's active playback session from Jellyfin's `ISessionManager`.
   - Refuses `409 AmbiguousSession` if two TVs are playing without a `deviceId`/`deviceName` filter, and refuses `409 StaleSession` if the last playback report is older than 60 seconds.
   - Projects the timestamp forward from `PositionTicks` plus report age (never when paused), widens the capture search window (`beforeMs = 5000 + ageMs`, `afterMs = 1500`), and deduplicates accidental double-presses within a 2-second bucket.
   - Rate-limited to 15 requests per minute per user (`429 RateLimited`).
2. **Per-user 3-minute TV-to-phone handoff (`GET` / `DELETE /Cleanyfin/marking/handoff`):**
   - When `mode` is `"both"` or `"handoff"`, Cleanyfin stores an ephemeral 3-minute intent keyed strictly to that user ID.
   - `GET /Cleanyfin/marking/handoff` re-checks item visibility before returning the title.
   - Opening `/cleanyfin` or `/cleanyfin/review` on your phone within 3 minutes shows a nonblocking banner (**Edit "&lt;Title&gt;" at mm:ss?**) with **Open editor** and **Not now**. Accepting opens the Review editor with 4 seconds of pre-roll and never discards unsaved edits.

## Advanced Integrations: Home Assistant

For households on Apple TV, Roku, webOS, or Tizen, or anyone who already automates their TV remote with Home Assistant, store your Jellyfin user token in `secrets.yaml` and call `quick-capture` via `rest_command`:

```yaml
# configuration.yaml
rest_command:
  cleanyfin_quick_mark:
    url: !secret cleanyfin_quick_capture_url # e.g. http://jellyfin.local:8096/Cleanyfin/marking/quick-capture
    method: POST
    headers:
      Authorization: !secret cleanyfin_user_auth # MediaBrowser Token="<user-access-token>"
      Content-Type: application/json
    payload: >
      {%- set body = {'mode': mode | default('mark')} -%}
      {%- if device_name is defined and device_name %}{% set body = dict(body, deviceName=device_name) %}{% endif -%}
      {{ body | to_json }}
```

- **Single press:** call `rest_command.cleanyfin_quick_mark` with `mode: "mark"` (silent mark, keep watching).
- **Long press:** call `rest_command.cleanyfin_quick_mark` with `mode: "both"` (marks the moment and arms the 3-minute **Edit on phone** banner).
