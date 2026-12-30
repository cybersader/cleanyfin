package com.cleanyfin.tvcompanion

import com.sun.net.httpserver.HttpServer
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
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

            val mark = client.quickCapture(baseUrl, auth.accessToken, "mark", "Living Room", "onn 4K Pro", "dev-1", category = "language")
            assertEquals(JellyfinClient.QuickCaptureOutcome.Marked(), mark)
            assertTrue(seenAuth.get()!!.contains("""Token="user-tok-xyz""""))
            val parsedMarkBody = JSONObject(seenBody.get()!!)
            assertEquals("mark", parsedMarkBody.getString("mode"))
            assertEquals("Living Room", parsedMarkBody.getString("deviceName"))
            assertEquals("language", parsedMarkBody.getString("category"))

            val handoff = client.quickCapture(baseUrl, auth.accessToken, "both", null, "onn 4K Pro", "dev-1")
            assertEquals(JellyfinClient.QuickCaptureOutcome.HandoffArmed(alreadyStored = false), handoff)
        } finally {
            server.stop(0)
        }
    }

    @Test
    fun parseQuickCaptureMapsAllStatusAndRefusalCodesCleanly() {
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.AlreadyMarked(atMs = 42_000L, itemName = "Arrival"),
            JellyfinClient.parseQuickCaptureResponse(200, """{"status":"already-stored","handoffActive":false,"atMs":42000,"itemName":"Arrival"}""", "mark"),
        )
        // Server handoffActive=false must NOT claim "Open Cleanyfin on your phone" even for mode=both.
        assertEquals(
            JellyfinClient.QuickCaptureOutcome.Marked(),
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
        // Empty or non-JSON HTTP 403 (e.g., Jellyfin parental schedule or proxy) must NOT wipe the saved token!
        val blank403 = JellyfinClient.parseQuickCaptureResponse(403, "{}", "mark")
        assertTrue("expected Refused for blank 403, got $blank403", blank403 is JellyfinClient.QuickCaptureOutcome.Refused && blank403.code == "Forbidden")
        val html403 = JellyfinClient.parseQuickCaptureResponse(403, "<html>Forbidden</html>", "mark")
        assertTrue("expected Refused for HTML 403, got $html403", html403 is JellyfinClient.QuickCaptureOutcome.Refused && html403.code == "Forbidden")
        // Household permission 403 refusals must NOT wipe the user's saved sign-in!
        for (perm in listOf("NotPermitted", "UnknownMember", "SecondReviewerRequired")) {
            val res = JellyfinClient.parseQuickCaptureResponse(403, """{"refusal":"$perm"}""", "mark")
            assertTrue("expected Refused for $perm, got $res", res is JellyfinClient.QuickCaptureOutcome.Refused && res.code == perm)
        }
        val noSess = JellyfinClient.parseQuickCaptureResponse(409, """{"refusal":"NoActiveSession"}""", "mark")
        assertTrue(noSess is JellyfinClient.QuickCaptureOutcome.Refused && noSess.message.contains("No active"))

        val ambig = JellyfinClient.parseQuickCaptureResponse(409, """{"refusal":"AmbiguousSession"}""", "mark")
        assertTrue(ambig is JellyfinClient.QuickCaptureOutcome.Refused && ambig.message.contains("TV's name"))

        val rate = JellyfinClient.parseQuickCaptureResponse(429, """{"refusal":"RateLimited"}""", "mark")
        assertTrue(rate is JellyfinClient.QuickCaptureOutcome.Refused && rate.code == "RateLimited")

        val transient = JellyfinClient.parseQuickCaptureResponse(503, """{"refusal":"SessionManagerUnavailable"}""", "mark")
        assertTrue(transient is JellyfinClient.QuickCaptureOutcome.TransientError)
    }

    @Test
    fun activePlaybackSelectionAndSpanCaptureJsonAreStrictAndHonest() {
        val nowMs = java.time.Instant.parse("2026-12-20T20:00:10Z").toEpochMilli()
        val sessions = """
            [
              {
                "UserId": "aaaa-bbbb",
                "DeviceName": "Living Room TV",
                "LastPlaybackCheckIn": "2026-12-20T20:00:05Z",
                "NowPlayingItem": { "Id": "1111-2222", "Name": "Test Movie", "RunTimeTicks": 6000000000 },
                "PlayState": { "PositionTicks": 1200000000, "IsPaused": false }
              }
            ]
        """.trimIndent()
        val found = JellyfinClient.selectActivePlayback(sessions, "aaaabbbb", null, nowMs)
        assertTrue(found is JellyfinClient.ActivePlaybackOutcome.Found)
        val snap = (found as JellyfinClient.ActivePlaybackOutcome.Found).snapshot
        assertEquals("11112222", snap.itemId)
        // Jellyfin already advanced PositionTicks, so the 5 s check-in age must not be added on top.
        assertEquals(120_000L, snap.atMs)
        assertEquals(5_000L, snap.reportAgeMs)

        // Stale playing session (>60s) is refused.
        val staleNow = java.time.Instant.parse("2026-12-20T20:02:00Z").toEpochMilli()
        val stale = JellyfinClient.selectActivePlayback(sessions, "aaaabbbb", null, staleNow)
        assertTrue(stale is JellyfinClient.ActivePlaybackOutcome.Refused && stale.code == "StaleSession")

        // Someone else is watching on this TV: only an administrator who chose "anyone" and named the TV may follow them.
        fun follow(tv: String?, anyone: Boolean, admin: Boolean) =
            JellyfinClient.selectActivePlayback(sessions, "someoneelse", tv, nowMs, anyone, admin)
        fun code(o: JellyfinClient.ActivePlaybackOutcome) = (o as? JellyfinClient.ActivePlaybackOutcome.Refused)?.code
        val tvName = org.json.JSONArray(sessions).getJSONObject(0).getString("DeviceName")
        assertTrue(follow(tvName, anyone = true, admin = true) is JellyfinClient.ActivePlaybackOutcome.Found)
        assertEquals("NoActiveSession", code(follow(tvName, anyone = false, admin = true)))
        assertEquals("AdminRequired", code(follow(tvName, anyone = true, admin = false)))
        assertEquals("DeviceNameRequired", code(follow(null, anyone = true, admin = true)))
        assertEquals("NoActiveSession", code(follow("Another room", anyone = true, admin = true)))

        val names = JellyfinClient.parseTvNames(
            """[{"DeviceName":null,"Client":"Web"},{"DeviceName":"Phone","Client":"Web","LastActivityDate":"2026-12-20T20:00:09Z"},
                {"DeviceName":"GoogleTV1","Client":"Wholphin","NowPlayingItem":{"Id":"1"},"LastActivityDate":"2026-12-20T20:00:01Z"},
                {"DeviceName":"googletv1","Client":"Web","LastActivityDate":"2026-12-20T19:00:00Z"},
                {"DeviceName":"Cleanyfin (box)","Client":"Cleanyfin TV Companion"}]""",
        )
        assertEquals(listOf("GoogleTV1", "Phone"), names.map { it.name })
        assertTrue(names.first().playing)
        assertEquals("GoogleTV1", JellyfinClient.ownTvName(names, " googletv1 "))
        assertNull(JellyfinClient.ownTvName(names, "GoogleTV"))
        assertNull(JellyfinClient.ownTvName(names, null))

        // The status in Settings: a missing plugin is told apart from a sign-in or server problem.
        val on = JellyfinClient.PluginStatus.ON
        assertEquals(on, JellyfinClient.parsePluginStatus(200, "{\"mayMark\":true}"))
        assertEquals(JellyfinClient.PluginStatus.ON_BUT_MAY_NOT_MARK, JellyfinClient.parsePluginStatus(200, "{\"mayMark\":false}"))
        assertEquals(JellyfinClient.PluginStatus.NOT_FOUND, JellyfinClient.parsePluginStatus(404, ""))
        assertEquals(JellyfinClient.PluginStatus.SIGN_IN_EXPIRED, JellyfinClient.parsePluginStatus(401, ""))
        assertEquals(JellyfinClient.PluginStatus.SIGN_IN_EXPIRED, JellyfinClient.parsePluginStatus(403, "{\"refusal\":\"NotAPerson\"}"))
        assertEquals(JellyfinClient.PluginStatus.ERROR, JellyfinClient.parsePluginStatus(502, "<html>"))
        assertEquals(JellyfinClient.PluginStatus.ERROR, JellyfinClient.parsePluginStatus(200, "<html>"))

        // Build strict capture-v1 span JSON.
        val spanJson = JellyfinClient.buildSpanCaptureJson(
            ref = "cap:test123",
            serverRef = "srv-1",
            actor = "jf:user:aaaabbbb",
            startItemId = "11112222",
            startAtMs = 100_000L,
            startReportAgeMs = 2_000L,
            end = snap,
            category = "violence",
        )
        val obj = JSONObject(spanJson)
        assertEquals(1, obj.getInt("captureVersion"))
        assertEquals("span", obj.getString("kind"))
        assertEquals("hotkey", obj.getString("surface"))
        assertEquals(100_000L, obj.getLong("atMs"))
        assertEquals(120_000L, obj.getLong("endAtMs"))
        assertEquals(6_500L, obj.getJSONObject("window").getLong("afterMs"))
        assertEquals("violence", obj.getString("category"))
        assertEquals("11112222", obj.getJSONObject("target").getString("mediaSourceId"))

        assertEquals("02:05", JellyfinClient.formatTimestampMs(125_000L))
        assertEquals("1:02:05", JellyfinClient.formatTimestampMs(3_725_000L))
    }

    @Test
    fun sceneSpanPositionDoesNotDriftBetweenPlayerReports() {
        // Shape measured on Jellyfin 10.11.11: one report at 2 s, then only PositionTicks keeps advancing.
        val checkInMs = java.time.Instant.parse("2026-12-20T20:00:02Z").toEpochMilli()
        fun at(positionMs: Long, nowMs: Long, paused: Boolean = false): JellyfinClient.ActivePlaybackSnapshot {
            val sessions = """
                [{ "UserId": "u1", "DeviceName": "LivingRoomTV", "LastPlaybackCheckIn": "2026-12-20T20:00:02Z",
                   "NowPlayingItem": { "Id": "m1", "Name": "Synthetic", "RunTimeTicks": 250000000 },
                   "PlayState": { "PositionTicks": ${positionMs * JellyfinClient.TICKS_PER_MS}, "IsPaused": $paused } }]
            """.trimIndent()
            val found = JellyfinClient.selectActivePlayback(sessions, "u1", "LivingRoomTV", nowMs)
            return (found as JellyfinClient.ActivePlaybackOutcome.Found).snapshot
        }
        for (elapsedMs in listOf(0L, 5_000L, 9_000L)) {
            assertEquals(2_000L + elapsedMs, at(2_000L + elapsedMs, checkInMs + elapsedMs).atMs)
        }
        // Still clamped to the runtime, and a paused session adds no drift allowance.
        assertEquals(25_000L, at(26_000L, checkInMs + 24_000L).atMs)
        assertEquals(0L, at(2_000L, checkInMs + 9_000L, paused = true).reportAgeMs)
    }

    @Test
    fun pausedLeftoverOnSameDeviceDoesNotHideActiveChildPlayback() {
        val nowMs = java.time.Instant.parse("2026-12-20T20:01:00Z").toEpochMilli()
        val sessions = """
            [
              {
                "UserId": "aaaa-1111",
                "DeviceId": "dev-tv",
                "DeviceName": "Living Room TV",
                "LastPlaybackCheckIn": "2026-12-20T20:00:30Z",
                "NowPlayingItem": { "Id": "1111-1111", "Name": "Parent Movie", "RunTimeTicks": 60000000000 },
                "PlayState": { "PositionTicks": 24000000000, "IsPaused": true }
              },
              {
                "UserId": "bbbb-2222",
                "DeviceId": "dev-tv",
                "DeviceName": "Living Room TV",
                "LastPlaybackCheckIn": "2026-12-20T20:00:59Z",
                "NowPlayingItem": { "Id": "2222-2222", "Name": "Child Movie", "RunTimeTicks": 60000000000 },
                "PlayState": { "PositionTicks": 100000000, "IsPaused": false }
              }
            ]
        """.trimIndent()

        val outcome = JellyfinClient.selectActivePlayback(
            sessionsJson = sessions,
            userId = "aaaa1111",
            targetDeviceName = "Living Room TV",
            serverNowMs = nowMs,
            anyViewer = true,
            isAdmin = true,
        )
        assertTrue("expected Found, got $outcome", outcome is JellyfinClient.ActivePlaybackOutcome.Found)
        assertEquals("22222222", (outcome as JellyfinClient.ActivePlaybackOutcome.Found).snapshot.itemId)
    }
}
