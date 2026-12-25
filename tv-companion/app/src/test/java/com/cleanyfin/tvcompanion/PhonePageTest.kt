package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Test

class PhonePageTest {
    @Test
    fun buildsAddressesAndKeepsAProxySubpath() {
        assertEquals("http://tv.local:8096/cleanyfin", PhonePage.MARK.urlFor("http://tv.local:8096/"))
        assertEquals("http://tv.local/cleanyfin/review", PhonePage.REVIEW.urlFor("http://tv.local"))
        assertEquals(
            "https://media.example.org/jellyfin/cleanyfin/profiles",
            PhonePage.PROFILES.urlFor("https://media.example.org/jellyfin"),
        )
    }

    @Test
    fun everyPageFitsInAQrCode() {
        for (page in PhonePage.entries) {
            assertNotNull(QrEncoder.encode(page.urlFor("https://jellyfin.household.internal.example.com:8920/subpath")))
        }
    }
}
