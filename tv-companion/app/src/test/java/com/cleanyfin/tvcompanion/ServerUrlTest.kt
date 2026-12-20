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
    fun prependsSelectedSchemeForBareHostInput() {
        val bareHttp = ServerUrl.normalize("jellyfin.local:8096", defaultScheme = "http") as ServerUrl.Result.Valid
        assertEquals("http://jellyfin.local:8096", bareHttp.normalized)
        assertTrue(bareHttp.isCleartext)

        val bareHttps = ServerUrl.normalize("media.example.com/jellyfin/", defaultScheme = "https") as ServerUrl.Result.Valid
        assertEquals("https://media.example.com/jellyfin", bareHttps.normalized)
        assertFalse(bareHttps.isCleartext)

        // Explicit scheme overrides defaultScheme toggle.
        val explicit = ServerUrl.normalize("https://media.example.com", defaultScheme = "http") as ServerUrl.Result.Valid
        assertEquals("https://media.example.com", explicit.normalized)
        assertFalse(explicit.isCleartext)
    }

    @Test
    fun splitSchemeSeparatesProtocolFromHost() {
        assertEquals(false to "jellyfin.local:8096", ServerUrl.splitScheme("http://jellyfin.local:8096"))
        assertEquals(true to "media.example.com/jf", ServerUrl.splitScheme("https://media.example.com/jf"))
        assertEquals(false to "", ServerUrl.splitScheme(""))
    }

    @Test
    fun rejectsMalformedUnsafeOrNonHttpUrls() {
        val bad = listOf(
            "",
            "   ",
            "ftp://jellyfin.local",
            "http://user:pass@jellyfin.local:8096",
            "user:pass@jellyfin.local:8096",
            "http://jellyfin.local:8096?foo=bar",
            "jellyfin.local:8096?foo=bar",
            "http://jellyfin.local:8096#frag",
            "http://jellyfin.local:8096\nX-Inject: 1",
            "jellyfin local:8096",
        )
        for (input in bad) {
            assertTrue("expected invalid for '$input'", ServerUrl.normalize(input) is ServerUrl.Result.Invalid)
        }
    }
}
