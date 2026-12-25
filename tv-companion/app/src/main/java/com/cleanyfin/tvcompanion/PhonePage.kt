package com.cleanyfin.tvcompanion

/** Cleanyfin's phone and computer pages, offered on the TV as a QR code and a typeable address. */
enum class PhonePage(val label: String, val path: String, val description: String) {
    MARK(
        "Mark scenes",
        "/cleanyfin",
        "Tap a button on your phone when something should be skipped or muted.",
    ),
    REVIEW(
        "Review and publish",
        "/cleanyfin/review",
        "Fix the timing of your marks, scan subtitles for words, and publish them so they take effect.",
    ),
    PROFILES(
        "Family filters",
        "/cleanyfin/profiles",
        "Choose what is skipped or muted for each person. Needs a Jellyfin administrator.",
    ),
    ;

    fun urlFor(serverUrl: String): String = serverUrl.trim().trimEnd('/') + path
}
