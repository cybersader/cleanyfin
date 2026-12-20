package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class KeyBindingPolicyTest {
    @Test
    fun essentialNavigationPowerAndVolumeKeysAreRejected() {
        val reserved = listOf(
            0, 3, 4, 19, 20, 21, 22, 23, 24, 25, 26, 66,
            84, 85, 86, 87, 88, 89, 90, 91, 96, 97,
            111, 164, 166, 167, 178, 187, 219, 223, 224, 231, 268, 269, 270, 271, 284,
        )
        for (code in reserved) {
            assertFalse("expected keyCode $code to be reserved", KeyBindingPolicy.isBindable(code))
        }
        assertFalse(KeyBindingPolicy.isBindable(-1))
    }

    @Test
    fun spareRemoteButtonsAreBindableAndLabeled() {
        val spare = listOf(82, 165, 172, 174, 175, 183, 184, 185, 186, 258)
        for (code in spare) {
            assertTrue("expected keyCode $code to be bindable", KeyBindingPolicy.isBindable(code))
        }
        assertEquals("BOOKMARK (code 174)", KeyBindingPolicy.labelFor(174))
        assertEquals("STAR / CUSTOM (code 258)", KeyBindingPolicy.labelFor(258))
        assertEquals("F12 (code 142)", KeyBindingPolicy.labelFor(142, "KEYCODE_F12"))
        assertEquals("Not bound", KeyBindingPolicy.labelFor(0))
    }
}
