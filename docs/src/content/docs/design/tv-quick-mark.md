---
title: On-TV Quick-Mark & Phone Handoff
description: Mark moments from your TV remote without touching Wholphin, then jump straight into the Review editor on your phone.
---

Cleanyfin keeps stock Jellyfin TV players (such as Google Play Wholphin) untouched while letting you mark a scene from the couch and optionally continue editing on your phone.

## Platform Compatibility Matrix

Cleanyfin focuses on maintainable paths instead of maintaining per-remote databases or player forks:

| Platform | Best-effort auto-skip playback | Phone marking (`/cleanyfin`) | TV remote quick-mark button | Notes |
|---|---|---|---|---|
| **Android TV / Google TV (Android 9+)** (onn. 4K / 4K Pro, Shield, Chromecast, Sony/TCL/Hisense, Fire TV) | Yes (via Jellyfin Media Segments, e.g. Wholphin) | Yes | **Yes** (`Cleanyfin TV` companion APK) | Uses Android TV Accessibility key filtering + non-focusable overlay; never forks Wholphin |
| **Apple TV (tvOS), Roku, LG webOS, Samsung Tizen** | Depends on client Media Segments support | **Yes** (works with any Jellyfin client) | Via Home Assistant only | Platforms restrict background key interception over third-party players |
| **Desktop & Mobile Web** | Yes (Jellyfin Web Media Segments) | **Yes** | Keyboard / browser `/cleanyfin` | Direct browser access to `/cleanyfin` and `/cleanyfin/review` |

## Android TV / Google TV Companion (`tv-companion/`)

The companion app in `tv-companion/` gives Android TV and Google TV households a zero-Home-Assistant one-button remote workflow:

- **Revocable per-user sign-in:** Authenticates via Jellyfin **Quick Connect** and encrypts the user access token in hardware-backed **Android Keystore (AES-256-GCM)**, bound to your server URL (never an API key; backups disabled).
- **Minimal background listener:** Uses an Android TV `AccessibilityService` with `canRetrieveWindowContent="false"` (never reads screen content) to catch one unused remote button — such as the **Star** button, **Free TV / Guide**, or an unused streaming-app button — while protecting essential navigation, playback, power, volume, and controller keys.
- **Single press vs. long press:** Single press marks quietly (`mode: "mark"`, showing a discreet 1.5s upper-right `✓ Marked` pill only after server acknowledgement). Long press (0.7s) marks and arms the 3-minute **Edit on phone** handoff (`mode: "both"`, showing `✓ Open Cleanyfin on your phone`).
- **One-time setup:** Once all 4 steps are complete, the **All Set** banner offers a one-click jump straight back to **Wholphin** or **Jellyfin**. You never need to open `Cleanyfin TV` again; manage and publish marks anytime from `/cleanyfin/review` on your phone or computer.

Build and sideload from `tv-companion/` (Google TV 12+ uses Wireless debugging pairing, or `adb connect <android-tv-ip>:5555` over LAN):

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## How Server-Side Quick-Capture & Phone Handoff Work

1. **Server-side quick-capture (`POST /Cleanyfin/marking/quick-capture`):**
   - Authenticated as a real Jellyfin user (API keys are refused with `403 NotAPerson`).
   - Reads the signed-in user's active playback session from Jellyfin's `ISessionManager`.
   - Enforces C-11 disambiguation: refuses `409 AmbiguousSession` if two TVs are playing without a `deviceId`/`deviceName` filter, and refuses `409 StaleSession` if the last playback report is older than 60 seconds.
   - Projects the timestamp forward from `PositionTicks` + report age (never when paused), widens the capture search window (`beforeMs = 5000 + ageMs`, `afterMs = 1500`), and deduplicates accidental double-presses within a 2-second bucket (`already-stored`).
   - Rate-limited to 15 requests per minute per user (`429 RateLimited`).
2. **Per-user 3-minute TV-to-phone handoff (`GET` / `DELETE /Cleanyfin/marking/handoff`):**
   - When `mode` is `"both"` (default) or `"handoff"`, Cleanyfin stores an ephemeral 3-minute intent keyed strictly to that user ID (never shared with other users or admins).
   - `GET /Cleanyfin/marking/handoff` always re-checks item visibility and rejects filtered shelf pointer items before returning the title.
   - Opening `/cleanyfin` or `/cleanyfin/review` on your phone within 3 minutes (or resuming the home-screen shortcut from background) shows a nonblocking banner: **Edit "&lt;Title&gt;" at mm:ss?** with **Open editor** and **Not now**.
   - Accepting jumps straight to `/cleanyfin/review?item=<id>&at=<ms>&capture=<ref>` with 4 seconds of pre-roll and never silently discards unsaved bounds. Dismissing clears the banner across devices while preserving the stored mark.

## Advanced Integrations: Home Assistant

For households on Apple TV, Roku, webOS, or Tizen — or anyone who already automates their TV remote with Home Assistant — store your Jellyfin user token in `secrets.yaml` and call `quick-capture` via `rest_command`:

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
