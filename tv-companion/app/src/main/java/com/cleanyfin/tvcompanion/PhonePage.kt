package com.cleanyfin.tvcompanion

/** Cleanyfin's phone and computer pages, offered on the TV as a QR code and a typeable address. */
enum class PhonePage(val label: String, val path: String, val description: String) {
    MARK(
        "Mark scenes",
        "/cleanyfin",
        "Tap a button on your phone when something should be skipped or muted.",
    ),
    REVIEW(
        "Check and turn on scenes",
        "/cleanyfin/review",
        "Set the start and end of each scene you marked, then turn the scenes on. Nothing is skipped before that.",
    ),
    PROFILES(
        "Family filters",
        "/cleanyfin/profiles",
        "Choose what is skipped or muted for each person. Needs a Jellyfin administrator.",
    ),
    ;

    fun urlFor(serverUrl: String): String = serverUrl.trim().trimEnd('/') + path
}
