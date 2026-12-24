# Cleanyfin Quick-Mark for Android TV and Google TV

Use a spare remote button to mark a moment while watching in Wholphin or Jellyfin TV. The companion works with the [Jellyfin plugin](../plugin/README.md) and requires no Home Assistant setup.

## Build and install

Install the APK from [GitHub Releases](https://github.com/cybersader/cleanyfin/releases) for Quick-Mark. To try experimental live muting, build both the plugin and companion from `main`. From the repository root, with a test device already connected to ADB:

```bash
cd tv-companion
./gradlew testDebugUnitTest assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## On-TV setup

1. Open **Cleanyfin Quick-Mark**, enter your Jellyfin server URL and select **Save Server**.
2. Select **Sign In with Quick Connect**. Approve the code under **Quick Connect** in Jellyfin with the account you use for playback.
3. Select **Pick Button** and press a spare key, such as a color key. Navigation, power and volume keys are protected.
4. Select **Open Accessibility Settings** and enable **Cleanyfin Quick-Mark**. The accessibility service listens for the chosen key and displays overlays. It cannot read window content.

The app encrypts the user token with AES-256-GCM using a key in Android Keystore. You can revoke the session in **Jellyfin Dashboard → Devices**.

## Mark with the remote

- **Quick-Mark Menu** is the default. Tap to open a focusable menu and use the D-pad to mark a moment, tag it or start and stop a scene. Hold to open the **Phone Remote** QR panel. A successful capture also offers a three-minute handoff. Open `/cleanyfin` or `/cleanyfin/review` on your phone as the same user to edit the moment.
- **Silent Instant Mark** changes a tap to an immediate mark with a small confirmation overlay. Hold to open the menu instead.

## Live Profanity Muting (Experimental)

1. Sign in, keep the accessibility service active and enter this TV's exact Jellyfin device name in the **Device filter** field in Step 1. Select **Save Server**. This field is optional for marking but required for live muting, so another device's playback cannot trigger it.
2. While audio is playing, select **Test TV Mute (2s)**. Listen for two seconds of silence followed by restored sound. Android may not control fixed-volume outputs, HDMI-CEC volume or bitstream passthrough. If sound continues, switch the TV output to decoded PCM and test again before relying on it.
3. Under **Live Profanity Muting (Experimental)**, select **On**. The **Timing cushion** adds padding before and after each span. Choose 0, 250 (default) or 500 ms. More padding can cover timing errors but may silence adjacent dialogue.

The plugin resolves mute spans for the signed-in viewer's [profile](../plugin/README.md#how-it-works) at `/Cleanyfin/marking/items/{itemId}/mutes`. The companion follows that TV's millisecond playback clock at `/Cleanyfin/marking/tv-clock`, falling back to Jellyfin's less precise `/Sessions` reports on older plugins. Both paths require the plugin's mute spans.

The companion mutes Android's media stream, which may affect other apps. It records ownership before muting so it can try to restore sound after a crash or restart without undoing a pre-existing mute. A successful diagnostic checks the output path only. Playback reports can lag, especially after a seek, so a word can still be audible.
