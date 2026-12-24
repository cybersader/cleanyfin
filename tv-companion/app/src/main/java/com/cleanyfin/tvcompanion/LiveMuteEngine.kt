package com.cleanyfin.tvcompanion

/**
 * Pure, deterministic playback clock interpolation and live mute state machine for Android TV.
 * Kept free of Android framework classes so every timing, padding, pause, seek, and user-mute
 * edge case is unit-tested in JVM JUnit tests.
 */
class LiveMuteEngine {
    data class MuteSpan(val startMs: Long, val endMs: Long)

    data class PlaybackClockAnchor(
        val itemId: String,
        val anchorPositionMs: Long,
        val anchorElapsedMs: Long,
        val paused: Boolean,
        val runtimeMs: Long,
    )

    enum class MuteDecision {
        NO_CHANGE,
        MUTE,
        UNMUTE,
    }

    companion object {
        const val MIN_PAD_MS = 0L
        const val MAX_PAD_MS = 1_500L

        /**
         * Expands each valid mute span by [padMs] on both ends (clamping to [0, runtimeMs] when
         * runtimeMs > 0), sorts by startMs, and merges overlapping or touching spans into clean
         * disjoint intervals suitable for binary search.
         */
        fun normalizeAndPadSpans(
            raw: List<MuteSpan>,
            padMs: Long,
            runtimeMs: Long = 0L,
        ): List<MuteSpan> {
            if (raw.isEmpty()) return emptyList()
            val safePad = padMs.coerceIn(MIN_PAD_MS, MAX_PAD_MS)
            val expanded = ArrayList<MuteSpan>(raw.size)
            for (span in raw) {
                if (span.startMs < 0L || span.endMs <= span.startMs) continue
                val start = maxOf(0L, span.startMs - safePad)
                var end = span.endMs + safePad
                if (runtimeMs > 0L && end > runtimeMs) {
                    end = runtimeMs
                }
                if (end > start) {
                    expanded.add(MuteSpan(start, end))
                }
            }
            if (expanded.size <= 1) return expanded
            expanded.sortWith(compareBy<MuteSpan> { it.startMs }.thenBy { it.endMs })
            val merged = ArrayList<MuteSpan>(expanded.size)
            var current = expanded[0]
            for (i in 1 until expanded.size) {
                val next = expanded[i]
                if (next.startMs <= current.endMs) {
                    if (next.endMs > current.endMs) {
                        current = MuteSpan(current.startMs, next.endMs)
                    }
                } else {
                    merged.add(current)
                    current = next
                }
            }
            merged.add(current)
            return merged
        }

        /** Binary search over sorted disjoint half-open intervals [startMs, endMs). */
        fun isPositionMuted(spans: List<MuteSpan>, posMs: Long): Boolean {
            if (spans.isEmpty() || posMs < 0L) return false
            var lo = 0
            var hi = spans.size - 1
            while (lo <= hi) {
                val mid = (lo + hi) ushr 1
                val s = spans[mid]
                when {
                    posMs < s.startMs -> hi = mid - 1
                    posMs >= s.endMs -> lo = mid + 1
                    else -> return true
                }
            }
            return false
        }

        fun estimatePositionMs(anchor: PlaybackClockAnchor, nowElapsedMs: Long): Long {
            val raw = if (anchor.paused) {
                anchor.anchorPositionMs
            } else {
                anchor.anchorPositionMs + maxOf(0L, nowElapsedMs - anchor.anchorElapsedMs)
            }
            val clampedLow = maxOf(0L, raw)
            return if (anchor.runtimeMs > 0L && clampedLow > anchor.runtimeMs) anchor.runtimeMs else clampedLow
        }
    }

    var anchor: PlaybackClockAnchor? = null
        private set

    var activeSpans: List<MuteSpan> = emptyList()
        private set

    var autoMuted: Boolean = false
        private set

    private var wasMutedBeforeAuto: Boolean = false

    fun updatePlayback(newAnchor: PlaybackClockAnchor?, spans: List<MuteSpan>): MuteDecision {
        val itemChanged = newAnchor?.itemId != anchor?.itemId
        anchor = newAnchor
        activeSpans = spans
        if (newAnchor == null || newAnchor.paused || spans.isEmpty() || itemChanged) {
            return releaseAutoMute()
        }
        return MuteDecision.NO_CHANGE
    }

    /**
     * Evaluates whether Android's STREAM_MUSIC should transition between muted and unmuted at
     * [nowElapsedMs], preserving any manual TV mute the user set before Cleanyfin muted.
     */
    fun evaluateTick(nowElapsedMs: Long, currentlySystemMuted: Boolean): MuteDecision {
        val a = anchor ?: return releaseAutoMute()
        if (a.paused || activeSpans.isEmpty()) {
            return releaseAutoMute()
        }
        val posMs = estimatePositionMs(a, nowElapsedMs)
        val shouldMute = isPositionMuted(activeSpans, posMs)
        return if (shouldMute) {
            if (!autoMuted) {
                wasMutedBeforeAuto = currentlySystemMuted
                autoMuted = true
                if (!currentlySystemMuted) MuteDecision.MUTE else MuteDecision.NO_CHANGE
            } else if (!currentlySystemMuted) {
                // Re-assert mute while still inside the span.
                wasMutedBeforeAuto = false
                MuteDecision.MUTE
            } else {
                MuteDecision.NO_CHANGE
            }
        } else {
            releaseAutoMute()
        }
    }

    fun releaseAutoMute(): MuteDecision {
        if (!autoMuted) return MuteDecision.NO_CHANGE
        val restoreUnmute = !wasMutedBeforeAuto
        autoMuted = false
        wasMutedBeforeAuto = false
        return if (restoreUnmute) MuteDecision.UNMUTE else MuteDecision.NO_CHANGE
    }

    fun reset(): MuteDecision {
        anchor = null
        activeSpans = emptyList()
        return releaseAutoMute()
    }
}
