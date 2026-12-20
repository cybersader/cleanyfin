# Cleanyfin TV Companion (Android TV APK)

Standalone Android TV helper app so you can mark a moment from your TV remote without touching Wholphin and without Home Assistant.

## What it does
- **Single press** on your chosen spare remote button: quietly marks the current playback timestamp (`mode: "mark"`) and shows a discreet 1.5-second `✓ Marked` pill in the upper-right corner only after Jellyfin acknowledges the mark.
- **Long press (0.7s)** on the same button: marks the moment AND arms the 3-minute **Edit on phone** handoff banner (`mode: "both"`), showing `✓ Open Cleanyfin on your phone`. Open `/cleanyfin` or `/cleanyfin/review` on your phone within 3 minutes to jump straight to that timestamp.
- **Zero interference with playback:** uses a minimal `AccessibilityService` with `canRetrieveWindowContent="false"` (never reads screen text) and a non-focusable, non-touchable `TYPE_ACCESSIBILITY_OVERLAY` pill so Wholphin never pauses or loses D-pad focus.
- **Revocable per-user auth:** signs in via Jellyfin **Quick Connect** and encrypts the user access token with hardware-backed **Android Keystore (AES-256-GCM)**. Never uses an API key, disables ADB/cloud backup, and can be revoked anytime under Jellyfin Dashboard -> Devices.

## Build and install

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb connect <your-android-tv-ip>:5555
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## On-TV setup (4 steps)
1. Open **Cleanyfin TV** from your Android TV apps list.
2. Enter your Jellyfin server URL (e.g. `http://jellyfin.local:8096` or `https://...`) and save.
3. Select **Sign In with Quick Connect** and approve the 6-digit code in your Jellyfin phone or browser app (**Settings -> Quick Connect**).
4. Select **Bind Remote Button**, press a spare key on your TV remote (such as Bookmark, Guide, Info, Star, or a color key; essential navigation, power, and volume keys are protected), then open **Accessibility Settings** and enable **Cleanyfin Quick-Mark Button**.
