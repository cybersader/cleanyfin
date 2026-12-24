package com.cleanyfin.tvcompanion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LiveMuteEngineTest {
    @Test
    fun normalizeAndPadExpandsClampsSortsAndMergesOverlappingSpans() {
        val raw = listOf(
            LiveMuteEngine.MuteSpan(60_000L, 61_000L),
            LiveMuteEngine.MuteSpan(61_200L, 62_000L), // overlaps after 250ms pad
            LiveMuteEngine.MuteSpan(100L, 500L),       // clamps start to 0
            LiveMuteEngine.MuteSpan(99_900L, 100_000L), // clamps end to runtimeMs
            LiveMuteEngine.MuteSpan(5_000L, 4_000L),   // invalid, dropped
        )
        val merged = LiveMuteEngine.normalizeAndPadSpans(raw, padMs = 250L, runtimeMs = 100_000L)
        assertEquals(
            listOf(
                LiveMuteEngine.MuteSpan(0L, 750L),
                LiveMuteEngine.MuteSpan(59_750L, 62_250L),
                LiveMuteEngine.MuteSpan(99_650L, 100_000L),
            ),
            merged,
        )
    }

    @Test
    fun isPositionMutedUsesHalfOpenBounds() {
        val spans = listOf(
            LiveMuteEngine.MuteSpan(10_000L, 11_000L),
            LiveMuteEngine.MuteSpan(25_000L, 26_500L),
        )
        assertFalse(LiveMuteEngine.isPositionMuted(spans, 9_999L))
        assertTrue(LiveMuteEngine.isPositionMuted(spans, 10_000L))
        assertTrue(LiveMuteEngine.isPositionMuted(spans, 10_999L))
        assertFalse(LiveMuteEngine.isPositionMuted(spans, 11_000L))
        assertTrue(LiveMuteEngine.isPositionMuted(spans, 25_500L))
        assertFalse(LiveMuteEngine.isPositionMuted(spans, 26_500L))
    }

    @Test
    fun evaluateTickMutesAndRestoresWhilePreservingManualMute() {
        val engine = LiveMuteEngine()
        val spans = listOf(LiveMuteEngine.MuteSpan(10_000L, 12_000L))
        val anchor = LiveMuteEngine.PlaybackClockAnchor(
            itemId = "item1",
            anchorPositionMs = 9_000L,
            anchorElapsedMs = 1_000L,
            paused = false,
            runtimeMs = 120_000L,
        )
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.updatePlayback(anchor, spans))

        // Before span: no change.
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.evaluateTick(nowElapsedMs = 1_500L, currentlySystemMuted = false))
        assertFalse(engine.autoMuted)

        // Enter span at elapsed 2_000 (pos 10_000): MUTE.
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(nowElapsedMs = 2_000L, currentlySystemMuted = false))
        assertTrue(engine.autoMuted)

        // Still inside span while muted: NO_CHANGE.
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.evaluateTick(nowElapsedMs = 3_000L, currentlySystemMuted = true))

        // Exit span at elapsed 4_000 (pos 12_000): UNMUTE.
        assertEquals(LiveMuteEngine.MuteDecision.UNMUTE, engine.evaluateTick(nowElapsedMs = 4_000L, currentlySystemMuted = true))
        assertFalse(engine.autoMuted)

        // If the user already muted the TV manually before entering a span, Cleanyfin must NEVER unmute it after.
        val engineManual = LiveMuteEngine()
        engineManual.updatePlayback(anchor, spans)
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engineManual.evaluateTick(nowElapsedMs = 2_000L, currentlySystemMuted = true))
        assertTrue(engineManual.autoMuted)
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engineManual.evaluateTick(nowElapsedMs = 4_000L, currentlySystemMuted = true))
        assertFalse(engineManual.autoMuted)
    }

    @Test
    fun pauseItemSwitchAndResetAlwaysReleaseAutoMute() {
        val engine = LiveMuteEngine()
        val spans = listOf(LiveMuteEngine.MuteSpan(10_000L, 20_000L))
        val playing = LiveMuteEngine.PlaybackClockAnchor("item1", 10_000L, 1_000L, paused = false, runtimeMs = 60_000L)
        engine.updatePlayback(playing, spans)
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(1_100L, currentlySystemMuted = false))

        // Pause releases mute immediately.
        assertEquals(
            LiveMuteEngine.MuteDecision.UNMUTE,
            engine.updatePlayback(playing.copy(paused = true), spans),
        )
        assertFalse(engine.autoMuted)

        // Switching items releases mute immediately.
        engine.updatePlayback(playing, spans)
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(1_100L, currentlySystemMuted = false))
        assertEquals(
            LiveMuteEngine.MuteDecision.UNMUTE,
            engine.updatePlayback(playing.copy(itemId = "item2"), emptyList()),
        )

        // Reset releases mute immediately.
        engine.updatePlayback(playing, spans)
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(1_100L, currentlySystemMuted = false))
        assertEquals(LiveMuteEngine.MuteDecision.UNMUTE, engine.reset())
        assertFalse(engine.autoMuted)
    }

    @Test
    fun parseItemMutesResponseHandlesSuccessAuthErrorsAndInvalidSpans() {
        val ok = JellyfinClient.parseItemMutesResponse(
            200,
            """{"itemId":"abc","profile":"Kids","isUnfiltered":false,"mutes":[{"startMs":1000,"endMs":2000},{"startMs":5000,"endMs":4000}]}""",
        )
        assertTrue(ok is JellyfinClient.ItemMutesOutcome.Ok)
        val parsed = (ok as JellyfinClient.ItemMutesOutcome.Ok).result
        assertEquals("Kids", parsed.profile)
        assertFalse(parsed.isUnfiltered)
        assertEquals(listOf(LiveMuteEngine.MuteSpan(1_000L, 2_000L)), parsed.mutes)

        assertTrue(JellyfinClient.parseItemMutesResponse(401, "") is JellyfinClient.ItemMutesOutcome.AuthExpired)
        assertTrue(
            JellyfinClient.parseItemMutesResponse(403, """{"refusal":"NotAPerson"}""")
                is JellyfinClient.ItemMutesOutcome.AuthExpired,
        )
        assertTrue(JellyfinClient.parseItemMutesResponse(404, "") is JellyfinClient.ItemMutesOutcome.Unavailable)
        assertTrue(JellyfinClient.parseItemMutesResponse(502, "") is JellyfinClient.ItemMutesOutcome.TransientError)
    }

    @Test
    fun midSpanUnmuteDoesNotSpamToggleAndResumesOnNextSpan() {
        val engine = LiveMuteEngine()
        val spans = listOf(
            LiveMuteEngine.MuteSpan(10_000L, 12_000L),
            LiveMuteEngine.MuteSpan(20_000L, 22_000L),
        )
        val anchor = LiveMuteEngine.PlaybackClockAnchor("item1", 9_000L, 1_000L, paused = false, runtimeMs = 60_000L)
        engine.updatePlayback(anchor, spans)

        // Enter span 1 -> MUTE once.
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(2_000L, currentlySystemMuted = false))
        assertTrue(engine.autoMuted)

        // If the stream reads back unmuted mid-span (user unmuted or CEC did not report mute), NEVER re-assert MUTE!
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.evaluateTick(2_500L, currentlySystemMuted = false))
        assertFalse(engine.autoMuted)
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.evaluateTick(3_000L, currentlySystemMuted = false))

        // Exit span 1 -> still NO_CHANGE.
        assertEquals(LiveMuteEngine.MuteDecision.NO_CHANGE, engine.evaluateTick(4_500L, currentlySystemMuted = false))

        // Enter span 2 at elapsed 12_000 (pos 20_000) -> MUTE resumes cleanly!
        assertEquals(LiveMuteEngine.MuteDecision.MUTE, engine.evaluateTick(12_000L, currentlySystemMuted = false))
        assertTrue(engine.autoMuted)
    }

    @Test
    fun parseTvClockResponseAndLegacyNoDoubleCountWork() {
        val ok = JellyfinClient.parseTvClockResponse(
            200,
            """{"serverNowMs":1766580000250,"itemId":"abc123","itemName":"Movie","positionMs":45120,"reportedAtMs":1766580000000,"paused":false,"runtimeMs":5400000,"clockSource":"progress"}""",
        )
        assertTrue(ok is JellyfinClient.TvClockOutcome.Found)
        val snap = (ok as JellyfinClient.TvClockOutcome.Found).snapshot
        assertEquals("abc123", snap.itemId)
        assertEquals(45_120L, snap.positionMs)
        assertEquals("progress", snap.clockSource)

        assertTrue(
            JellyfinClient.parseTvClockResponse(404, """{"refusal":"NoActiveSession"}""")
                is JellyfinClient.TvClockOutcome.Refused,
        )
        assertTrue(JellyfinClient.parseTvClockResponse(404, "") is JellyfinClient.TvClockOutcome.EndpointNotFound)
        assertTrue(JellyfinClient.parseTvClockResponse(401, "") is JellyfinClient.TvClockOutcome.AuthExpired)

        // Legacy fallback with addReportAge = false does not double-count Jellyfin's synthetic +1s/s PositionTicks.
        val sessions = """[{"UserId":"u1","DeviceName":"Living Room TV","LastPlaybackCheckIn":"2026-12-24T12:00:00Z","NowPlayingItem":{"Id":"item1","Name":"Film","RunTimeTicks":36000000000},"PlayState":{"PositionTicks":180000000,"IsPaused":false}}]"""
        val serverNow = java.time.Instant.parse("2026-12-24T12:00:08Z").toEpochMilli()
        val legacy = JellyfinClient.selectActivePlayback(sessions, "u1", "Living Room TV", serverNow, addReportAge = false)
        assertTrue(legacy is JellyfinClient.ActivePlaybackOutcome.Found)
        assertEquals(18_000L, (legacy as JellyfinClient.ActivePlaybackOutcome.Found).snapshot.atMs)
    }
}
