package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class KeyPressTrackerTest {
    @Test
    fun singlePressFiresOnReleaseBeforeLongPressThreshold() {
        val tracker = KeyPressTracker(longPressMs = 650L, debounceMs = 400L)
        val down = tracker.onKeyDown(repeatCount = 0, nowMs = 1_000L)
        assertTrue(down.consumed)
        assertTrue(down.scheduleLongPressTimer)

        val up = tracker.onKeyUp(canceled = false, nowMs = 1_200L)
        assertEquals(KeyPressTracker.PressAction.SINGLE_PRESS, up)

        // Late timer from the completed press must be ignored.
        assertNull(tracker.onLongPressTimeout(down.generation, nowMs = 1_650L))
    }

    @Test
    fun longPressFiresOnceAndSuppressesSubsequentUp() {
        val tracker = KeyPressTracker(longPressMs = 650L, debounceMs = 400L)
        val down = tracker.onKeyDown(repeatCount = 0, nowMs = 2_000L)
        assertTrue(down.scheduleLongPressTimer)

        // Key repeats while held are consumed without rescheduling.
        val repeat = tracker.onKeyDown(repeatCount = 1, nowMs = 2_300L)
        assertTrue(repeat.consumed)
        assertFalse(repeat.scheduleLongPressTimer)

        val longAction = tracker.onLongPressTimeout(down.generation, nowMs = 2_650L)
        assertEquals(KeyPressTracker.PressAction.LONG_PRESS, longAction)

        // Releasing after long press must NOT also fire a single press.
        assertNull(tracker.onKeyUp(canceled = false, nowMs = 2_900L))
    }

    @Test
    fun canceledUpDoesNotFireSinglePress() {
        val tracker = KeyPressTracker()
        tracker.onKeyDown(repeatCount = 0, nowMs = 5_000L)
        assertNull(tracker.onKeyUp(canceled = true, nowMs = 5_100L))
    }

    @Test
    fun debounceSuppressesAccidentalDoubleTapWithinCooldown() {
        val tracker = KeyPressTracker(longPressMs = 650L, debounceMs = 400L)
        tracker.onKeyDown(0, 10_000L)
        assertEquals(KeyPressTracker.PressAction.SINGLE_PRESS, tracker.onKeyUp(false, 10_100L))

        // Second tap 150ms later is suppressed.
        tracker.onKeyDown(0, 10_200L)
        assertNull(tracker.onKeyUp(false, 10_250L))

        // Tap after cooldown succeeds.
        tracker.onKeyDown(0, 10_550L)
        assertEquals(KeyPressTracker.PressAction.SINGLE_PRESS, tracker.onKeyUp(false, 10_600L))
    }

    @Test
    fun resetClearsInFlightPress() {
        val tracker = KeyPressTracker()
        val down = tracker.onKeyDown(0, 20_000L)
        tracker.reset()
        assertNull(tracker.onLongPressTimeout(down.generation, 20_700L))
        assertNull(tracker.onKeyUp(false, 20_800L))
    }
}
