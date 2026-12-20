package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class QrEncoderTest {
    @Test
    fun encodesShortAndLongUrlsWithValidFinderAndTimingPatterns() {
        val urls = listOf(
            "http://tv.local/cleanyfin" to 2, // 25 bytes <= 26 (v2 M capacity)
            "http://jellyfin.local/cleanyfin" to 3, // 31 bytes <= 42 (v3 M capacity)
            "https://media.example.org/jellyfin/cleanyfin" to 4, // 44 bytes <= 62 (v4 M capacity)
        )
        for ((url, expectedVersion) in urls) {
            val qr = QrEncoder.encode(url)
            assertNotNull("Expected QR matrix for $url", qr)
            qr!!
            assertEquals(expectedVersion, qr.version)
            assertEquals('M', qr.level)
            assertEquals(17 + 4 * expectedVersion, qr.size)

            // Verify all three 7x7 finder patterns (outer dark ring, inner light ring, 3x3 dark core).
            val origins = listOf(0 to 0, 0 to (qr.size - 7), (qr.size - 7) to 0)
            for ((r0, c0) in origins) {
                for (dr in 0..6) {
                    for (dc in 0..6) {
                        val ring = maxOf(kotlin.math.abs(dr - 3), kotlin.math.abs(dc - 3))
                        val expectedDark = ring != 2
                        assertEquals("finder ($r0,$c0)+($dr,$dc)", expectedDark, qr.isDark(r0 + dr, c0 + dc))
                    }
                }
            }

            // Timing patterns on row 6 and col 6.
            for (i in 8 until qr.size - 8) {
                assertEquals(i % 2 == 0, qr.isDark(6, i))
                assertEquals(i % 2 == 0, qr.isDark(i, 6))
            }

            // Always-dark module at (4*version + 9, 8).
            assertTrue(qr.isDark(qr.size - 8, 8))
        }
    }

    @Test
    fun rejectsEmptyAndOversizedStrings() {
        assertNull(QrEncoder.encode(""))
        assertNull(QrEncoder.encode("a".repeat(200)))
    }

    @Test
    fun version1FitsTinyUrlAndVersion6FitsLongerLanUrl() {
        val tiny = QrEncoder.encode("http://a/c")
        assertNotNull(tiny)
        assertEquals(1, tiny!!.version)
        assertEquals(21, tiny.size)

        val longer = QrEncoder.encode("https://jellyfin.household.internal.example.com:8920/subpath/cleanyfin")
        assertNotNull(longer)
        assertTrue(longer!!.version in 4..6)
        assertFalse(longer.modules.all { it })
        assertFalse(longer.modules.none { it })
    }
}
