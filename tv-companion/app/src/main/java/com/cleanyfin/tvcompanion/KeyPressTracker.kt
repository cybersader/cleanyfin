package com.cleanyfin.tvcompanion

/**
 * Pure state machine separating single press (quiet mark) from long press
 * (mark + arm 3-minute Edit on phone handoff) on the bound spare remote key.
 */
class KeyPressTracker(
    val longPressMs: Long = DEFAULT_LONG_PRESS_MS,
    val debounceMs: Long = DEFAULT_DEBOUNCE_MS,
) {
    companion object {
        const val DEFAULT_LONG_PRESS_MS = 700L
        const val DEFAULT_DEBOUNCE_MS = 400L
    }

    enum class PressAction {
        SINGLE_PRESS,
        LONG_PRESS,
    }

    data class DownResult(
        val consumed: Boolean,
        val scheduleLongPressTimer: Boolean,
        val generation: Long,
    )

    private var pressed = false
    private var longPressFired = false
    private var generation = 0L
    private var lastFiredAtMs = Long.MIN_VALUE

    fun onKeyDown(repeatCount: Int, nowMs: Long): DownResult {
        if (pressed) {
            // Consume key repeats while button is held down so underlying apps never see them.
            return DownResult(consumed = true, scheduleLongPressTimer = false, generation = generation)
        }
        if (repeatCount > 0) {
            return DownResult(consumed = true, scheduleLongPressTimer = false, generation = generation)
        }
        pressed = true
        longPressFired = false
        generation++
        return DownResult(consumed = true, scheduleLongPressTimer = true, generation = generation)
    }

    fun onLongPressTimeout(timerGeneration: Long, nowMs: Long): PressAction? {
        if (!pressed || longPressFired || timerGeneration != generation) {
            return null
        }
        longPressFired = true
        if (isDebounced(nowMs)) {
            return null
        }
        lastFiredAtMs = nowMs
        return PressAction.LONG_PRESS
    }

    fun onKeyUp(canceled: Boolean, nowMs: Long): PressAction? {
        if (!pressed) {
            return null
        }
        pressed = false
        val alreadyFired = longPressFired
        longPressFired = false
        generation++
        if (canceled || alreadyFired) {
            return null
        }
        if (isDebounced(nowMs)) {
            return null
        }
        lastFiredAtMs = nowMs
        return PressAction.SINGLE_PRESS
    }

    fun reset() {
        pressed = false
        longPressFired = false
        generation++
    }

    private fun isDebounced(nowMs: Long): Boolean {
        return lastFiredAtMs != Long.MIN_VALUE && (nowMs - lastFiredAtMs) in 0 until debounceMs
    }
}
