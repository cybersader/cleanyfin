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

## Phase B: Standalone Android TV Companion APK (planned)

For households without Home Assistant, the Phase B companion app will:
- Authenticate via Jellyfin **Quick Connect** to obtain a revocable per-user access token stored in **Android Keystore** (never an API key).
- Use a minimal Android TV `AccessibilityService` to intercept one user-chosen spare remote key without pausing Wholphin.
- Show a discreet 1.5-second upper-corner checkmark only after server acknowledgement (no category labels or viewer names on screen).
- Queue failed requests locally if Wi-Fi drops briefly.

Before building the Phase B APK, confirm on your specific Google TV box that an `AccessibilityService` receives the chosen spare key while Wholphin is playing without triggering a pause or overlay steal.
