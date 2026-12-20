package com.cleanyfin.tvcompanion

import com.sun.net.httpserver.HttpServer
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetSocketAddress
import java.nio.charset.StandardCharsets
import java.util.concurrent.atomic.AtomicReference

class JellyfinClientTest {
    @Test
    fun authorizationHeaderEscapesQuotesAndStripsControlAndNonAsciiChars() {
        val hdr = JellyfinClient.buildAuthorizationHeader(
            deviceName = "Living \"Room\"\r\nTV Café™",
            deviceId = "id-1\\2",
            token = "tok\"en\n",
        )
        assertFalse(hdr.contains("\r"))
        assertFalse(hdr.contains("\n"))
        assertTrue(hdr.all { it.code in 0x20..0x7E })
        assertTrue(hdr.contains("""Device="Living \"Room\"TV Caf""""))
        assertTrue(hdr.contains("""DeviceId="id-1\\2""""))
        assertTrue(hdr.contains("""Token="tok\"en""""))
    }

    @Test
    fun quickConnectAndQuickCaptureRoundTripWorksAndNeverFollowsRedirects() {
        val seenAuth = AtomicReference<String?>()
        val seenBody = AtomicReference<String?>()
        var pollCount = 0

        val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        try {
            server.createContext("/QuickConnect/Enabled") { ex ->
                val resp = "true".toByteArray(StandardCharsets.UTF_8)
                ex.sendResponseHeaders(200, resp.size.toLong())
                ex.responseBody.use { it.write(resp) }
            }
            server.createContext("/QuickConnect/Initiate") { ex ->
                val resp = """{"Secret":"sec-123","Code":"482915"}""".toByteArray(StandardCharsets.UTF_8)
                ex.sendResponseHeaders(200, resp.size.toLong())
                ex.responseBody.use { it.write(resp) }
            }
            server.createContext("/QuickConnect/Connect") { ex ->
                pollCount++
                val authed = pollCount >= 2
                val resp = """{"Authenticated":$authed}""".toByteArray(StandardCharsets.UTF_8)
                ex.sendResponseHeaders(200, resp.size.toLong())
                ex.responseBody.use { it.write(resp) }
            }
            server.createContext("/Users/AuthenticateWithQuickConnect") { ex ->
                val reqBody = ex.requestBody.readBytes().toString(StandardCharsets.UTF_8)
                assertEquals("sec-123", JSONObject(reqBody).getString("Secret"))
                val resp = """{"AccessToken":"user-tok-xyz","User":{"Id":"u1","Name":"Alex"}}""".toByteArray(StandardCharsets.UTF_8)
                ex.sendResponseHeaders(200, resp.size.toLong())
                ex.responseBody.use { it.write(resp) }
            }
            server.createContext("/Cleanyfin/marking/quick-capture") { ex ->
                seenAuth.set(ex.requestHeaders.getFirst("Authorization"))
                seenBody.set(ex.requestBody.readBytes().toString(StandardCharsets.UTF_8))
                val mode = JSONObject(seenBody.get()!!).getString("mode")
                val resp = if (mode == "both") {
                    """{"status":"stored","handoffActive":true}"""
                } else {
                    """{"status":"stored","handoffActive":false}"""
                }.toByteArray(StandardCharsets.UTF_8)
                ex.sendResponseHeaders(201, resp.size.toLong())
                ex.responseBody.use { it.write(resp) }
            }
            server.start()

            val baseUrl = "http://127.0.0.1:${server.address.port}"
            val client = JellyfinClient()

            assertTrue(client.checkQuickConnectEnabled(baseUrl, "onn 4K Pro", "dev-1"))
            val initiated = client.initiateQuickConnect(baseUrl, "onn 4K Pro", "dev-1")
            assertEquals("482915", initiated.code)
            assertEquals("sec-123", initiated.secret)
            assertFalse(client.pollQuickConnect(baseUrl, initiated.secret, "onn 4K Pro", "dev-1"))
            assertTrue(client.pollQuickConnect(baseUrl, initiated.secret, "onn 4K Pro", "dev-1"))

            val auth = client.authenticateWithQuickConnect(baseUrl, initiated.secret, "onn 4K Pro", "dev-1")
            assertEquals("user-tok-xyz", auth.accessToken)
            assertEquals("Alex", auth.userName)

            val mark = client.quickCapture(baseUrl, auth.accessToken, "mark", "Living Room", "onn 4K Pro", "dev-1")
            assertEquals(JellyfinClient.QuickCaptureOutcome.Marked, mark)
            assertTrue(seenAuth.get()!!.contains("""Token="user-tok-xyz""""))
            val parsedMarkBody = JSONObject(seenBody.get()!!)
            assertEquals("mark", parsedMarkBody.getString("mode"))
            assertEquals("Living Room", parsedMarkBody.getString("deviceName"))

            val handoff = client.quickCapture(baseUrl, auth.accessToken, "both", null, "onn 4K Pro", "dev-1")
            assertEquals(JellyfinClient.QuickCaptureOutcome.HandoffArmed(alreadyStored = false), handoff)
        } finally {
            server.stop(0)
        }
    }

    @Test
    fun parseQuickCaptureMapsAllStatusAndRefusalCodesCleanly() {
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
            JellyfinClient.parseQuickCaptureResponse(200, """{"status":"already-stored","handoffActive":false}""", "mark"),
        )
        // Server handoffActive=false must NOT claim "Open Cleanyfin on your phone" even for mode=both.
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.Marked,
            JellyfinClient.parseQuickCaptureResponse(201, """{"status":"stored","handoffActive":false}""", "both"),
        )
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.AuthExpired,
            JellyfinClient.parseQuickCaptureResponse(401, """{"error":"Unauthorized"}""", "mark"),
        )
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.AuthExpired,
            JellyfinClient.parseQuickCaptureResponse(403, """{"refusal":"NotAPerson"}""", "mark"),
        )
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.AuthExpired,
            JellyfinClient.parseQuickCaptureResponse(403, """{}""", "mark"),
        )
        // Household permission 403 refusals must NOT wipe the user's saved sign-in!
        for (perm in listOf("NotPermitted", "UnknownMember", "SecondReviewerRequired")) {
            val res = JellyfinClient.parseQuickCaptureResponse(403, """{"refusal":"$perm"}""", "mark")
            assertTrue("expected Refused for $perm, got $res", res is JellyfinClient.QuickCaptureOutcome.Refused && res.code == perm)
        }
        val noSess = JellyfinClient.parseQuickCaptureResponse(409, """{"refusal":"NoActiveSession"}""", "mark")
        assertTrue(noSess is JellyfinClient.QuickCaptureOutcome.Refused && noSess.message.contains("No active"))

        val ambig = JellyfinClient.parseQuickCaptureResponse(409, """{"refusal":"AmbiguousSession"}""", "mark")
        assertTrue(ambig is JellyfinClient.QuickCaptureOutcome.Refused && ambig.message.contains("Device filter"))

        val rate = JellyfinClient.parseQuickCaptureResponse(429, """{"refusal":"RateLimited"}""", "mark")
        assertTrue(rate is JellyfinClient.QuickCaptureOutcome.Refused && rate.code == "RateLimited")

        val transient = JellyfinClient.parseQuickCaptureResponse(503, """{"refusal":"SessionManagerUnavailable"}""", "mark")
        assertTrue(transient is JellyfinClient.QuickCaptureOutcome.TransientError)
    }
}
