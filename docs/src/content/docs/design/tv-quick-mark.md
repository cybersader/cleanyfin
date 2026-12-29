---
title: On-TV Quick-Mark & Phone Handoff
description: Mark moments from your TV remote or Jellyfin Web player without forking Wholphin, use live profanity muting on Web and experimental Google TV, and jump straight into Review on your phone.
sidebar:
  order: 5
---

Cleanyfin keeps stock Jellyfin TV players (such as Google Play Wholphin and Jellyfin for Android TV) untouched while letting you mark a scene from the couch, mute profanity live on supported setups, and optionally continue editing on your phone.

## Platform Compatibility Matrix

Cleanyfin focuses on maintainable paths instead of per-remote databases or forked media players:

| Platform | Best-effort auto-skip playback | Live per-viewer profanity muting | Phone marking (`/cleanyfin`) | Direct in-session marking | Notes |
| --- | --- | --- | --- | --- | --- |
| **Android TV / Google TV (Android 9+)** (onn. 4K / 4K Pro, Shield, Chromecast, Sony/TCL/Hisense, Fire TV) | Yes (via Jellyfin Media Segments, for example Wholphin) | **Experimental prototype** (`TvLiveMuteController` in `tv-companion/`) | Yes | **Yes** (`Cleanyfin Quick-Mark` companion APK) | Uses Android TV Accessibility key filtering with a focusable Quick-Mark drawer (plus offline QR code) or silent corner toast; never forks Wholphin |
| **Desktop & Mobile Web** | Yes (Jellyfin Web Media Segments) | **Yes** (built-in `osd.js` via `/Cleanyfin/marking/items/{itemId}/mutes`) | Yes | **Yes** (built-in Web OSD button, `Shift+M`, `Shift+S`) | Injected in memory by `WebOsdPipeline.cs` with zero disk edits (compatible with `FileTransformation`) |
| **Apple TV (tvOS), Roku, LG webOS, Samsung Tizen** | Depends on client Media Segments support | No (use `.edl`/`.mcf` on Kodi/MPlayer where supported) | **Yes** (works with any Jellyfin client) | Via Home Assistant `rest_command` | Platforms restrict background key interception and external audio control over third-party apps |

## Android TV / Google TV Companion (`tv-companion/`)

The companion app (**Cleanyfin Quick-Mark**) in `tv-companion/` gives Android TV and Google TV households a zero-Home-Assistant remote workflow:

- **Revocable per-user sign-in:** Authenticates via Jellyfin **Quick Connect** and encrypts the user access token in hardware-backed **Android Keystore (AES-256-GCM)**, bound to your server URL (never an API key, with Android backups disabled).
- **Minimal background listener:** Uses an Android TV `AccessibilityService` with `canRetrieveWindowContent="false"` (never reads screen content) to catch one unused remote button (such as **Star**, **Free TV / Guide**, or an unused streaming-app button) while protecting essential navigation, playback, power, volume, and controller keys.
- **Two trigger modes:**
  - **Show a menu (default):** Pressing your bound remote button opens a quiet side drawer right over video playback where you can stamp a moment, start or end a scene span, pick a quick tag, or choose **Open on phone (QR code)** to show an offline ISO/IEC 18004 QR code and arm a 3-minute handoff (`mode: "both"`). Holding the button (0.7 seconds) jumps straight to the QR panel and arms the 3-minute handoff (`mode: "both"`).
  - **Mark instantly:** Single press marks quietly (`mode: "mark"`, showing a discreet 1.8-second upper-right `✓ Marked` pill only after server acknowledgement). Long press (0.7 seconds) opens the Quick-Mark menu instead.
- **One-time setup:** Four numbered steps cover the server address, sign-in, the Accessibility permission and the remote button. After that the app opens on a short start screen with launch buttons for **Wholphin** or **Jellyfin**, and the steps stay behind **Settings**.
- **Phone and computer pages:** The start screen shows a QR code and a typeable address for `/cleanyfin`, `/cleanyfin/review` and `/cleanyfin/profiles`.

### Live Profanity Muting (Experimental)

On `main`, the Google TV companion also includes an opt-in **Live Profanity Muting** prototype (`TvLiveMuteController`) that mutes TV audio during `mute`-action spans without forking Wholphin or Jellyfin TV:

- **Millisecond playback clock (`/Cleanyfin/marking/tv-clock`):** Instead of relying on whole-second HTTP `Date` headers or Jellyfin's synthetic 1-second session timer (which can double-count playback position), the plugin's `TvPlaybackClock` tracks real non-automated `ISessionManager.PlaybackProgress` events and serves exact millisecond playback anchors on `GET /Cleanyfin/marking/tv-clock`. The companion pairs that clock with the signed-in viewer's mute spans from `GET /Cleanyfin/marking/items/{itemId}/mutes` and runs a dedicated 40 ms audio tick loop separate from network polling so a slow HTTP request never stalls unmuting.
- **Required `deviceName` target filter:** Live TV muting requires configuring an explicit target `deviceName` (matching the TV player's Jellyfin device name) so playback on another TV, phone, or browser in the household can never mute the wrong television.
- **Follows whoever is watching (R19):** With **Anyone on this TV** selected and an administrator signed in, the app sends `viewers=anyone` and the plugin returns the playback on that named TV plus its `viewerId`. The app then asks for that person's spans with `GET /Cleanyfin/marking/items/{itemId}/mutes?viewer={userId}`, which only an administrator may do for someone else.
- **Built-in 2-second hardware check:** The setup screen includes a **Test a 2-second mute** button that briefly mutes `AudioManager.STREAM_MUSIC` for two seconds and reports whether Android actually muted the stream, letting you verify compatibility before movie night.
- **Crash-safe audio restoration:** Before muting, `TvLiveMuteController` synchronously persists a `cleanyfinOwnsMute` flag. If the app crashes, is force-stopped, or updates mid-span while muted, it automatically unmutes TV audio on restart.
- **Hardware and HDMI-CEC passthrough limits:** Because this prototype relies on Android `AudioManager.STREAM_MUSIC`, it checks `AudioManager.isVolumeFixed` and reads back `isStreamMute` after the first mute. On fixed-volume or HDMI-CEC bitstream passthrough setups where Android cannot mute the stream locally (for example, certain AVRs or soundbars controlled purely over CEC), the controller detects the limitation and halts immediately rather than repeatedly toggling CEC mute.

### Installing on Android TV / Google TV

Download the release APK from [GitHub Releases](https://github.com/cybersader/cleanyfin/releases) or build locally from `tv-companion/` and sideload via ADB (Google TV 12+ supports Wireless debugging pairing):

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## Jellyfin Web In-Player OSD & Live Profanity Muting

When **Enable Jellyfin Web player controls and live profanity muting** is enabled in Cleanyfin plugin settings (on by default), `WebOsdPipeline.cs` injects `osd.js` strictly in memory (zero disk edits, content-hash cache-busted, compatible with `FileTransformation`) to provide both in-player marking and live per-viewer profanity muting:

- **In-player marking:** Click the Cleanyfin control in the video player bar, press **`Shift+M`** to stamp an instant capture at the current playback time, or press **`Shift+S`** to start and close a scene span.
- **Live per-viewer profanity muting:** While playing an item in Jellyfin Web, `osd.js` fetches the signed-in viewer's resolved mute spans from `GET /Cleanyfin/marking/items/{itemId}/mutes` (respecting the viewer's `/cleanyfin/profiles` rules) and mutes/unmutes the HTML5 `<video>` element right on cue without skipping video or losing plot. Because `mute` segments stay separate from native `skip` segments, profanity is muted cleanly while visual cuts continue using native Media Segments skips.
- The overlay syncs with the server clock, reuses your active Jellyfin Web session credentials, and works inside fullscreen playback without touching any files on disk.

## How Server-Side Quick-Capture & Phone Handoff Work

1. **Server-side quick-capture (`POST /Cleanyfin/marking/quick-capture`):**
   - Authenticated as a real Jellyfin user (API keys are refused with `403 NotAPerson`).
   - Reads the signed-in user's active playback session from Jellyfin's `ISessionManager`.
   - With `"viewers": "anyone"`, an administrator can mark whatever is playing on the TV named in `deviceName`, whichever account is watching. Without a TV name it refuses `409 DeviceNameRequired`, and for anyone else it refuses `409 AdminRequired` unless their own account is playing (R19).
   - Refuses `409 AmbiguousSession` if two TVs are playing without a `deviceId`/`deviceName` filter, and refuses `409 StaleSession` if the last playback report is older than 60 seconds while playing, or 5 minutes while paused.
   - Projects the timestamp forward from the player's own last progress report plus its age (never when paused). If no report has been recorded yet, it uses Jellyfin's `PositionTicks` as is, because Jellyfin already advances that value every second. It then widens the capture search window (`beforeMs = min(600000, 5000 + ageMs)` while playing, or `5000` while paused; `afterMs = 1500`), and deduplicates accidental double-presses within a 2-second bucket.
   - Rate-limited to 15 requests per minute per user (`429 RateLimited`).
2. **Per-user 3-minute TV-to-phone handoff (`GET` / `DELETE /Cleanyfin/marking/handoff`):**
   - When `mode` is `"both"` or `"handoff"`, Cleanyfin stores an ephemeral 3-minute intent keyed strictly to that user ID.
   - `GET /Cleanyfin/marking/handoff` re-checks item visibility before returning the title.
   - Opening `/cleanyfin` or `/cleanyfin/review` on your phone within 3 minutes shows a nonblocking banner that offers to open that moment, with **Not now** beside it. Accepting opens that scene on the review page, ready to trim. Trims on a scene that was already open are kept in that browser tab.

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
