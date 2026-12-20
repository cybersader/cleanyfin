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
    fun spareRemoteButtonsAndOemScanCodesAreBindableAndMatched() {
        val spare = listOf(17, 82, 165, 172, 174, 175, 183, 184, 185, 186, 258, 265)
        for (code in spare) {
            assertTrue("expected keyCode $code to be bindable", KeyBindingPolicy.isBindable(code))
        }
        // OEM-only buttons that send keyCode=0 with a non-zero scanCode are bindable and matched strictly.
        assertFalse(KeyBindingPolicy.isBindable(0, 0))
        assertTrue(KeyBindingPolicy.isBindable(0, 766))
        assertTrue(KeyBindingPolicy.matchesTrigger(0, 766, 0, 766))
        assertFalse(KeyBindingPolicy.matchesTrigger(0, 767, 0, 766))
        assertFalse(KeyBindingPolicy.matchesTrigger(174, 766, 0, 766))
        assertTrue(KeyBindingPolicy.matchesTrigger(174, 0, 174, 0))

        assertEquals("BOOKMARK / STAR (code 174)", KeyBindingPolicy.labelFor(174))
        assertEquals("STAR / CUSTOM (code 258)", KeyBindingPolicy.labelFor(258))
        assertEquals("F12 (code 142)", KeyBindingPolicy.labelFor(142, "KEYCODE_F12"))
        assertEquals("Custom remote button (scan 766)", KeyBindingPolicy.labelFor(0, null, 766))
        assertEquals("Not set yet", KeyBindingPolicy.labelFor(0))
    }
}
