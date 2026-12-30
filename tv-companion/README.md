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

1. Open **Cleanyfin Quick-Mark**, enter your Jellyfin server address and select **Save**.
2. Select **Sign in with a code**. Approve the code under **Quick Connect** in Jellyfin with the account you use for playback.
3. Select **Open Accessibility settings** and enable **Cleanyfin Quick-Mark**. The accessibility service listens for the chosen key and displays overlays. It cannot read window content.
4. Select **Choose button** and press a spare key, such as a color key. Navigation, power and volume keys are protected.

The app encrypts the user token with AES-256-GCM using a key in Android Keystore. You can revoke the session in **Jellyfin Dashboard → Devices**.

Once all four steps are done, the app opens on a short start screen and keeps the steps behind **Settings**.

**Is Cleanyfin working?** at the top of Settings shows whether the Cleanyfin plugin is on in Jellyfin and whether this TV's name is set. The app can't see whether your player skips scenes by itself: in Wholphin's settings, set **Skip commercials behavior** to **Skip automatically**.

## Share the TV with your family

Under **This TV's name in Jellyfin** in Settings:

1. Check the highlighted name. Cleanyfin lists the names Jellyfin knows, and chooses one for you when it matches this TV's name in Android settings. Jellyfin forgets its players when it restarts, so the list can be empty; select **Use "(this TV's Android name)"**, or start a movie on this TV, come back and pick the entry marked "playing now". **Type a name** is there as a fallback. Give each TV its own name in Android settings: if two share one and both are playing, Cleanyfin follows only your own account or refuses to guess, and if only the other TV is playing, Cleanyfin would act on that one.
2. Choose whose movies Cleanyfin works on:
   - **Anyone on this TV** is the default. The remote button marks whatever is playing on this TV, and word muting uses the watcher's own rules. Sign in to Cleanyfin with a Jellyfin administrator account.
   - **Only my account** ignores movies played by anyone else.

## Open Cleanyfin on your phone or computer

The start screen shows a QR code and a typeable address for each page: **Mark scenes** (`/cleanyfin`), **Check and turn on scenes** (`/cleanyfin/review`) and **Family filters** (`/cleanyfin/profiles`, which needs a Jellyfin administrator). Move between the three buttons to change the code. The code contains only the page address, using the server address saved on the TV, so your phone must be able to reach that address and you sign in there separately.

## Mark with the remote

- **Show a menu** is the default. Tap to open a focusable menu and use the D-pad to mark a moment, tag it or start and stop a scene. Choosing **Open on phone (QR code)** in the menu, or holding the button, opens a QR code for your phone and arms a three-minute handoff. Open `/cleanyfin` or `/cleanyfin/review` on your phone as the same user to edit the moment.
- **Mark instantly** changes a tap to an immediate mark with a small confirmation overlay. Hold to open the menu instead.

## Mute words on this TV (experimental)

1. Sign in, keep the accessibility service active and choose this TV's name under **This TV's name in Jellyfin** (see above). Word muting needs the name, so another device's playback cannot trigger it.
2. While audio is playing, select **Test a 2-second mute**. Listen for two seconds of silence followed by restored sound. Android may not control fixed-volume outputs, HDMI-CEC volume or bitstream passthrough. If sound continues, switch the TV output to decoded PCM and test again before relying on it.
3. Under **Mute words on this TV (experimental)**, select **On**. **Mute a little early and late** adds padding before and after each span. Choose 0, 0.25 seconds (default) or 0.5 seconds. More padding can cover timing errors but may silence adjacent dialogue.

The plugin resolves mute spans for the watcher's [profile](../plugin/README.md#how-it-works) at `/Cleanyfin/marking/items/{itemId}/mutes`. The companion follows that TV's millisecond playback clock at `/Cleanyfin/marking/tv-clock`, falling back to Jellyfin's less precise `/Sessions` reports on older plugins. Both paths require the plugin's mute spans.

The companion mutes Android's media stream, which may affect other apps. It records ownership before muting so it can try to restore sound after a crash or restart without undoing a pre-existing mute. A successful diagnostic checks the output path only. Playback reports can lag, especially after a seek, so a word can still be audible.
