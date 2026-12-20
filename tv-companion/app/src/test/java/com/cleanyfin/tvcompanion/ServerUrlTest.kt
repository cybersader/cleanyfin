package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerUrlTest {
    @Test
    fun acceptsAndNormalizesHttpAndHttpsServerUrls() {
        val http = ServerUrl.normalize("  http://jellyfin.local:8096///  ") as ServerUrl.Result.Valid
        assertEquals("http://jellyfin.local:8096", http.normalized)
        assertTrue(http.isCleartext)

        val https = ServerUrl.normalize("https://media.example.com/jellyfin/") as ServerUrl.Result.Valid
        assertEquals("https://media.example.com/jellyfin", https.normalized)
        assertFalse(https.isCleartext)
    }

    @Test
    fun rejectsMalformedUnsafeOrNonHttpUrls() {
        val bad = listOf(
            "",
            "   ",
            "ftp://jellyfin.local",
            "jellyfin.local:8096",
            "http://user:pass@jellyfin.local:8096",
            "http://jellyfin.local:8096?foo=bar",
            "http://jellyfin.local:8096#frag",
            "http://jellyfin.local:8096\nX-Inject: 1",
            "http://jellyfin local:8096",
        )
        for (input in bad) {
            assertTrue("expected invalid for '$input'", ServerUrl.normalize(input) is ServerUrl.Result.Invalid)
        }
    }
}
