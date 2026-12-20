package com.cleanyfin.tvcompanion

/**
 * Prevents binding essential Android TV navigation, power, or volume keys so the
 * companion accessibility service can never lock the user out of their TV remote.
 * Supports both standard Android keyCodes and OEM-only buttons (keyCode == 0 with scanCode > 0).
 * Uses literal Android KeyEvent constants so unit tests run directly on the JVM.
 */
object KeyBindingPolicy {
    const val UNBOUND = 0

    // Android KeyEvent keyCode constants for essential keys that must never be hijacked.
    private val RESERVED_KEY_CODES = setOf(
        3,   // KEYCODE_HOME
        4,   // KEYCODE_BACK
        19,  // KEYCODE_DPAD_UP
        20,  // KEYCODE_DPAD_DOWN
        21,  // KEYCODE_DPAD_LEFT
        22,  // KEYCODE_DPAD_RIGHT
        23,  // KEYCODE_DPAD_CENTER
        24,  // KEYCODE_VOLUME_UP
        25,  // KEYCODE_VOLUME_DOWN
        26,  // KEYCODE_POWER
        66,  // KEYCODE_ENTER
        84,  // KEYCODE_SEARCH
        85,  // KEYCODE_MEDIA_PLAY_PAUSE
        86,  // KEYCODE_MEDIA_STOP
        87,  // KEYCODE_MEDIA_NEXT
        88,  // KEYCODE_MEDIA_PREVIOUS
        89,  // KEYCODE_MEDIA_REWIND
        90,  // KEYCODE_MEDIA_FAST_FORWARD
        91,  // KEYCODE_MUTE
        96,  // KEYCODE_BUTTON_A
        97,  // KEYCODE_BUTTON_B
        111, // KEYCODE_ESCAPE
        126, // KEYCODE_MEDIA_PLAY
        127, // KEYCODE_MEDIA_PAUSE
        160, // KEYCODE_NUMPAD_ENTER
        164, // KEYCODE_VOLUME_MUTE
        166, // KEYCODE_CHANNEL_UP
        167, // KEYCODE_CHANNEL_DOWN
        176, // KEYCODE_SETTINGS
        178, // KEYCODE_TV_INPUT
        187, // KEYCODE_APP_SWITCH
        219, // KEYCODE_ASSIST
        223, // KEYCODE_SLEEP
        224, // KEYCODE_WAKEUP
        231, // KEYCODE_VOICE_ASSIST
        268, // KEYCODE_DPAD_UP_LEFT
        269, // KEYCODE_DPAD_DOWN_LEFT
        270, // KEYCODE_DPAD_UP_RIGHT
        271, // KEYCODE_DPAD_DOWN_RIGHT
        276, // KEYCODE_SOFT_SLEEP
        284, // KEYCODE_ALL_APPS
    )

    private val FRIENDLY_NAMES = mapOf(
        17 to "STAR",
        82 to "MENU",
        165 to "INFO",
        172 to "GUIDE",
        174 to "BOOKMARK / STAR",
        175 to "CAPTIONS",
        183 to "RED",
        184 to "GREEN",
        185 to "YELLOW",
        186 to "BLUE",
        188 to "BUTTON 1",
        189 to "BUTTON 2",
        190 to "BUTTON 3",
        191 to "BUTTON 4",
        228 to "LAST CHANNEL",
        258 to "STAR / CUSTOM",
        265 to "STAR / CUSTOM",
    )

    fun isBindable(keyCode: Int, scanCode: Int = 0): Boolean {
        if (keyCode > 0) return keyCode !in RESERVED_KEY_CODES
        return keyCode == 0 && scanCode > 0
    }

    fun matchesTrigger(
        eventKeyCode: Int,
        eventScanCode: Int,
        boundKeyCode: Int,
        boundScanCode: Int,
    ): Boolean {
        if (boundKeyCode > 0) {
            return eventKeyCode == boundKeyCode
        }
        if (boundScanCode > 0) {
            return eventKeyCode == 0 && eventScanCode == boundScanCode
        }
        return false
    }

    fun labelFor(keyCode: Int, androidKeyName: String? = null, scanCode: Int = 0): String {
        if (keyCode <= 0) {
            return if (scanCode > 0) "Custom remote button (scan $scanCode)" else "Not set yet"
        }
        val friendly = FRIENDLY_NAMES[keyCode]
        if (friendly != null) return "$friendly (code $keyCode)"
        val cleaned = androidKeyName?.removePrefix("KEYCODE_")?.replace('_', ' ')
        return if (!cleaned.isNullOrBlank()) "$cleaned (code $keyCode)" else "Key $keyCode"
    }
}
