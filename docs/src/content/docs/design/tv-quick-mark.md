---
title: On-TV Quick-Mark & Phone Handoff
description: Mark moments from your TV remote without touching Wholphin, then jump straight into the Review editor on your phone.
---

Cleanyfin keeps stock Google Play Wholphin untouched while letting you mark a scene from the couch with a single remote press and optionally continue editing on your phone.

## How it works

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

## Phase A: Home Assistant TV-Remote Recipe (recommended today)

Store your Jellyfin user token inside Home Assistant's `secrets.yaml` rather than inside a third-party Android key-mapper URL:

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

Recommended couch bindings:
- **Single press** (spare remote key or HA button): call `rest_command.cleanyfin_quick_mark` with `mode: "mark"` (silent mark, keep watching).
- **Long press**: call `rest_command.cleanyfin_quick_mark` with `mode: "both"` (marks the moment and arms the 3-minute **Edit on phone** banner; optionally push a Home Assistant mobile notification linking to `/cleanyfin/review`).

## Phase B: Standalone Android TV Companion APK (`tv-companion/`)

For households without Home Assistant (or anyone who wants one-button remote marking directly on Android TV / Google TV boxes like the onn. 4K Pro), the companion app in `tv-companion/`:
- Authenticates via Jellyfin **Quick Connect** to obtain a revocable per-user access token encrypted in hardware-backed **Android Keystore (AES-256-GCM)** (never an API key; backup disabled).
- Uses a minimal Android TV `AccessibilityService` (`canRetrieveWindowContent="false"`, never reading screen content) to intercept one user-chosen spare remote key without pausing Wholphin, while blocking essential navigation, power, and volume keys from being bound.
- Maps **single press** to a quiet mark (`mode: "mark"`) and **long press (0.7s)** to mark plus the 3-minute phone handoff (`mode: "both"`).
- Shows a discreet non-focusable `TYPE_ACCESSIBILITY_OVERLAY` upper-corner pill (`✓ Marked` or `✓ Open Cleanyfin on your phone`) only after server acknowledgement, with no category labels or viewer names on screen.
- Performs one bounded transient retry (within 3 seconds) if Wi-Fi drops briefly, and never retries stale requests.

Build and sideload from `tv-companion/` (Google TV 12+ uses Wireless debugging pairing, or `adb connect <android-tv-ip>:5555` over LAN):

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

Then open **Cleanyfin TV** on your TV, save your Jellyfin URL, approve the 6-digit Quick Connect code, bind a spare remote button, enable **Cleanyfin Quick-Mark Button** in Android TV Accessibility Settings, and confirm your chosen spare key fires cleanly while Wholphin plays without pausing.
