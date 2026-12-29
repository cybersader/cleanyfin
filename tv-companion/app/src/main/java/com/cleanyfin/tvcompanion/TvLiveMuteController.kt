package com.cleanyfin.tvcompanion

import android.content.Context
import android.media.AudioManager
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * In-process bridge so MainActivity can notify the running AccessibilityService immediately
 * when the user toggles Live Profanity Muting, changes the timing cushion, signs in/out, or
 * runs the 2-second TV audio mute diagnostic test under the controller's lock.
 */
object LiveMuteBridge {
    data class MuteTestStart(
        val started: Boolean,
        val fixedVolume: Boolean,
        val mutedNow: Boolean,
        val message: String,
    )

    @Volatile
    var onConfigChanged: (() -> Unit)? = null

    @Volatile
    var onRunMuteTest: (((MuteTestStart) -> Unit, (Boolean, String) -> Unit) -> Unit)? = null

    @Volatile
    var liveStatus: String = ""

    fun notifyConfigChanged() {
        onConfigChanged?.invoke()
    }
}

/**
 * Background playback-synced audio muter for Google TV / Android TV.
 *
 * Hardening invariants:
 * - Separate poll (HTTP I/O) and tick (40 ms) executors so a slow HTTP call never stalls unmuting.
 * - Generation counter + permanent `closed` flag prevent any late HTTP response from muting after
 *   stop/sign-out/destroy.
 * - Synchronous `store.cleanyfinOwnsMute` flag (written via `commit()` before muting) recovers
 *   sound automatically on service restart after a crash, force-stop, or app update mid-span.
 * - Checks `AudioManager.isVolumeFixed` and reads back `isStreamMute` after the first mute; if
 *   Android does not actually mute (common on HDMI-CEC full-volume / bitstream passthrough setups),
 *   stops immediately instead of repeatedly toggling CEC mute.
 * - Uses the plugin's millisecond `/Cleanyfin/marking/tv-clock` endpoint (avoiding Jellyfin's
 *   synthetic +1 s/s `PositionTicks` double-count and whole-second HTTP `Date` jitter) and requires
 *   an explicit target Device filter so playback on another device never mutes this TV.
 */
class TvLiveMuteController(
    context: Context,
    private val store: SecureTokenStore,
    private val client: JellyfinClient,
) {
    companion object {
        private const val POLL_PLAYING_MS = 2_500L
        private const val POLL_PAUSED_MS = 1_500L
        private const val POLL_RETRY_TRANSIENT_MS = 1_500L
        private const val POLL_IDLE_MS = 5_000L
        private const val TICK_INTERVAL_MS = 40L
        private const val MUTES_REFRESH_MS = 60_000L
        private const val MAX_ANCHOR_RTT_MS = 1_500L
        private const val MAX_TRANSIENT_ANCHOR_AGE_MS = 10_000L
        private const val TEST_MUTE_DURATION_MS = 2_000L
    }

    private val audioManager = context.applicationContext.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val mainHandler = Handler(Looper.getMainLooper())
    private val engine = LiveMuteEngine()
    private val lock = Any()

    private var pollExecutor: ScheduledExecutorService? = null
    private var tickExecutor: ScheduledExecutorService? = null
    private var pollFuture: ScheduledFuture<*>? = null
    private var tickFuture: ScheduledFuture<*>? = null

    private var closed: Boolean = false
    private var generation: Long = 0L
    private var unsupportedOutput: Boolean = false
    private var testMuteInProgress: Boolean = false
    private var testMuteRestoreUnmute: Boolean = false
    private var testMuteRestoreRunnable: Runnable? = null

    private var cachedTokenGen: Long = -1L
    private var cachedUserId: String? = null
    private var cachedServerUrl: String? = null
    private var cachedItemId: String? = null
    private var cachedViewerId: String? = null
    private var cachedRawMutes: List<LiveMuteEngine.MuteSpan> = emptyList()
    private var cachedProfileName: String = ""
    private var cachedMutesFetchedAtMs: Long = 0L
    private var cachedPadMs: Long = -1L
    private var lastHealthyPollElapsedMs: Long = 0L

    init {
        recoverOrphanedMuteOnStartup()
    }

    /** Restores TV audio if a previous process crashed, was force-stopped, or updated mid-span while muted. */
    private fun recoverOrphanedMuteOnStartup() {
        synchronized(lock) {
            if (!store.cleanyfinOwnsMute) return
            try {
                if (isStreamMutedSafe()) {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                }
            } catch (_: Exception) {
                // Best-effort recovery.
            } finally {
                if (!isStreamMutedSafe()) {
                    store.cleanyfinOwnsMute = false
                }
            }
        }
    }

    fun syncWithConfig() {
        synchronized(lock) {
            if (closed) return

            val serverUrl = store.serverUrl
            val targetDevice = store.targetDeviceName.trim()
            val tokenGen = store.tokenGeneration

            // Reset cached identity whenever a different user signs in or server changes.
            if (cachedTokenGen != tokenGen || cachedServerUrl != serverUrl) {
                cachedTokenGen = tokenGen
                cachedServerUrl = serverUrl
                cachedUserId = null
                cachedItemId = null
                cachedRawMutes = emptyList()
                cachedProfileName = ""
                cachedMutesFetchedAtMs = 0L
                unsupportedOutput = false
            }

            if (!store.liveMuteEnabled) {
                stopLocked(shutdownExecutors = false)
                unsupportedOutput = false
                LiveMuteBridge.liveStatus = "Off"
                return
            }

            if (!store.hasStoredTokenFor(serverUrl)) {
                stopLocked(shutdownExecutors = false)
                LiveMuteBridge.liveStatus = "Waiting for sign-in"
                return
            }

            if (targetDevice.isEmpty()) {
                stopLocked(shutdownExecutors = false)
                LiveMuteBridge.liveStatus = "Choose this TV's name in Settings first"
                return
            }

            if (isVolumeFixedSafe()) {
                stopLocked(shutdownExecutors = false)
                unsupportedOutput = true
                LiveMuteBridge.liveStatus = "Unsupported TV audio (fixed/CEC volume; switch to PCM)"
                return
            }

            unsupportedOutput = false

            // Re-apply padding immediately if the user changed the cushion while a movie is playing.
            val currentPad = store.liveMutePadMs
            if (cachedPadMs != currentPad && cachedItemId != null) {
                cachedPadMs = currentPad
                val runtime = engine.anchor?.runtimeMs ?: 0L
                val padded = LiveMuteEngine.normalizeAndPadSpans(cachedRawMutes, currentPad, runtime)
                applyDecisionLocked(engine.updatePlayback(engine.anchor, padded))
                updateTickScheduleLocked()
            }

            ensureExecutorsLocked()
            if (pollFuture == null || pollFuture!!.isCancelled || pollFuture!!.isDone) {
                LiveMuteBridge.liveStatus = "Watching $targetDevice"
                scheduleNextPollLocked(delayMs = 200L, expectedGen = generation)
            }
        }
    }

    /**
     * Runs the 2-second TV mute diagnostic under this controller's lock so it cannot race with
     * live muting, uses the crash-safe `cleanyfinOwnsMute` flag, and restores audio on the main
     * thread's `Handler` (never blocked by background HTTP calls).
     */
    fun runMuteTest(
        onStarted: (LiveMuteBridge.MuteTestStart) -> Unit,
        onFinished: (Boolean, String) -> Unit,
    ) {
        val result: LiveMuteBridge.MuteTestStart
        synchronized(lock) {
            if (closed || testMuteInProgress) return
            // Release any active auto-mute cleanly before sampling the baseline mute state.
            applyDecisionLocked(engine.releaseAutoMute())

            val fixedVolume = isVolumeFixedSafe()
            val wasMuted = isStreamMutedSafe()
            testMuteInProgress = true
            testMuteRestoreUnmute = !wasMuted
            if (testMuteRestoreUnmute) {
                store.cleanyfinOwnsMute = true
            }

            var adjustFailed = false
            try {
                audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
            } catch (_: Exception) {
                adjustFailed = true
            }

            if (adjustFailed) {
                testMuteInProgress = false
                testMuteRestoreUnmute = false
                if (!wasMuted) store.cleanyfinOwnsMute = false
                result = LiveMuteBridge.MuteTestStart(
                    started = false,
                    fixedVolume = fixedVolume,
                    mutedNow = false,
                    message = "Android refused to mute media audio on this device.",
                )
            } else {
                val mutedNow = isStreamMutedSafe()
                if (!mutedNow) {
                    // Android did not actually mute (HDMI-CEC/bitstream passthrough). Do not leave ownsMute stuck true.
                    testMuteRestoreUnmute = false
                    store.cleanyfinOwnsMute = false
                }
                val msg = when {
                    fixedVolume -> "TV reports fixed volume (likely HDMI-CEC or bitstream passthrough). Testing for 2 seconds..."
                    !mutedNow -> "Android reported media audio is still unmuted (likely HDMI-CEC or passthrough). Switch TV audio output to PCM."
                    else -> "TV media audio muted for 2 seconds. If you still hear sound, switch TV audio output to PCM."
                }
                result = LiveMuteBridge.MuteTestStart(
                    started = true,
                    fixedVolume = fixedVolume,
                    mutedNow = mutedNow,
                    message = msg,
                )

                val restore = Runnable {
                    val problem = fixedVolume || !mutedNow
                    finishMuteTestLocked()
                    val finalMsg = if (problem) {
                        "Mute test finished. This TV reports fixed or passthrough audio; switch TV audio output to PCM for live muting."
                    } else {
                        "Mute test finished and audio restored. Ready to test live on a movie."
                    }
                    onFinished(problem, finalMsg)
                }
                testMuteRestoreRunnable = restore
                mainHandler.postDelayed(restore, TEST_MUTE_DURATION_MS)
            }
        }
        mainHandler.post { onStarted(result) }
    }

    private fun finishMuteTestLocked() {
        synchronized(lock) {
            testMuteRestoreRunnable?.let { mainHandler.removeCallbacks(it) }
            testMuteRestoreRunnable = null
            if (!testMuteInProgress) return
            val shouldUnmute = testMuteRestoreUnmute
            testMuteInProgress = false
            testMuteRestoreUnmute = false
            if (shouldUnmute) {
                try {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                } catch (_: Exception) {
                    // Best-effort restore.
                }
                if (!isStreamMutedSafe()) {
                    store.cleanyfinOwnsMute = false
                }
            }
        }
    }

    /** Permanent teardown called only from AccessibilityService.onDestroy(). */
    fun destroy() {
        synchronized(lock) {
            closed = true
            finishMuteTestLocked()
            stopLocked(shutdownExecutors = true)
            LiveMuteBridge.liveStatus = "Off"
        }
    }

    private fun ensureExecutorsLocked() {
        if (pollExecutor == null || pollExecutor!!.isShutdown) {
            pollExecutor = Executors.newSingleThreadScheduledExecutor { r ->
                Thread(r, "cleanyfin-tv-mute-poll").apply { isDaemon = true }
            }
        }
        if (tickExecutor == null || tickExecutor!!.isShutdown) {
            tickExecutor = Executors.newSingleThreadScheduledExecutor { r ->
                Thread(r, "cleanyfin-tv-mute-tick").apply { isDaemon = true }
            }
        }
    }

    private fun stopLocked(shutdownExecutors: Boolean) {
        generation += 1L
        pollFuture?.cancel(false)
        pollFuture = null
        tickFuture?.cancel(false)
        tickFuture = null
        applyDecisionLocked(engine.reset())
        cachedItemId = null
        cachedRawMutes = emptyList()
        cachedProfileName = ""
        cachedMutesFetchedAtMs = 0L
        cachedPadMs = -1L
        lastHealthyPollElapsedMs = 0L
        if (shutdownExecutors) {
            pollExecutor?.shutdownNow()
            pollExecutor = null
            tickExecutor?.shutdownNow()
            tickExecutor = null
        }
    }

    private fun scheduleNextPollLocked(delayMs: Long, expectedGen: Long) {
        if (closed || expectedGen != generation) return
        pollFuture?.cancel(false)
        val exec = pollExecutor ?: return
        if (exec.isShutdown) return
        pollFuture = exec.schedule({ runPollSafe(expectedGen) }, delayMs, TimeUnit.MILLISECONDS)
    }

    private fun updateTickScheduleLocked() {
        val active = !closed &&
            !unsupportedOutput &&
            engine.anchor != null &&
            !engine.anchor!!.paused &&
            engine.activeSpans.isNotEmpty()
        if (active) {
            if (tickFuture == null || tickFuture!!.isCancelled || tickFuture!!.isDone) {
                val exec = tickExecutor ?: return
                if (!exec.isShutdown) {
                    val expectedGen = generation
                    tickFuture = exec.scheduleWithFixedDelay(
                        { runTickSafe(expectedGen) },
                        0L,
                        TICK_INTERVAL_MS,
                        TimeUnit.MILLISECONDS,
                    )
                }
            }
        } else {
            tickFuture?.cancel(false)
            tickFuture = null
        }
    }

    private fun runTickSafe(expectedGen: Long) {
        synchronized(lock) {
            if (closed || expectedGen != generation || testMuteInProgress || unsupportedOutput) return
            if (!store.liveMuteEnabled) {
                stopLocked(shutdownExecutors = false)
                return
            }
            val mutedNow = isStreamMutedSafe()
            val decision = engine.evaluateTick(SystemClock.elapsedRealtime(), mutedNow)
            applyDecisionLocked(decision)
            if (!engine.autoMuted && !testMuteInProgress && store.cleanyfinOwnsMute && !mutedNow) {
                store.cleanyfinOwnsMute = false
            }
            if (unsupportedOutput) {
                updateTickScheduleLocked()
            }
        }
    }

    private fun runPollSafe(expectedGen: Long) {
        val serverUrl: String
        val targetDevice: String
        synchronized(lock) {
            if (closed || expectedGen != generation || unsupportedOutput) return
            serverUrl = store.serverUrl
            targetDevice = store.targetDeviceName.trim()
            if (!store.liveMuteEnabled || !store.hasStoredTokenFor(serverUrl) || targetDevice.isEmpty()) {
                stopLocked(shutdownExecutors = false)
                LiveMuteBridge.liveStatus = when {
                    !store.liveMuteEnabled -> "Off"
                    !store.hasStoredTokenFor(serverUrl) -> "Waiting for sign-in"
                    else -> "Choose this TV's name in Settings first"
                }
                return
            }
        }

        val token = store.loadToken(serverUrl)
        if (token.isNullOrBlank()) {
            synchronized(lock) {
                if (closed || expectedGen != generation) return
                // Transient Keystore error: retry if ciphertext is still stored instead of stopping permanently.
                if (store.hasStoredTokenFor(serverUrl)) {
                    LiveMuteBridge.liveStatus = "Keystore busy, retrying"
                    scheduleNextPollLocked(POLL_IDLE_MS, expectedGen)
                } else {
                    stopLocked(shutdownExecutors = false)
                    LiveMuteBridge.liveStatus = "Sign in again"
                }
            }
            return
        }

        val clientDeviceName = store.clientDeviceName()
        val clientDeviceId = store.getOrCreateDeviceId()

        val pollStartElapsed = SystemClock.elapsedRealtime()
        val clockOutcome = client.fetchTvClock(
            serverUrl = serverUrl,
            token = token,
            targetDeviceName = targetDevice,
            clientDeviceName = clientDeviceName,
            clientDeviceId = clientDeviceId,
            anyViewer = store.followAnyViewer,
        )

        when (clockOutcome) {
            is JellyfinClient.TvClockOutcome.Found -> {
                val pollEndElapsed = SystemClock.elapsedRealtime()
                val rttMs = maxOf(0L, pollEndElapsed - pollStartElapsed)
                val snap = clockOutcome.snapshot
                handleFoundPlayback(
                    expectedGen = expectedGen,
                    serverUrl = serverUrl,
                    token = token,
                    itemId = snap.itemId,
                    viewerId = snap.viewerId,
                    itemName = snap.itemName,
                    positionMs = snap.positionMs,
                    paused = snap.paused,
                    runtimeMs = snap.runtimeMs,
                    anchorElapsedMs = pollStartElapsed + (rttMs / 2L),
                    rttMs = rttMs,
                    clientDeviceName = clientDeviceName,
                    clientDeviceId = clientDeviceId,
                )
            }

            is JellyfinClient.TvClockOutcome.EndpointNotFound -> {
                // Older plugin without /tv-clock: fall back cleanly to /Sessions without double-counting report age.
                runLegacySessionsFallback(expectedGen, serverUrl, token, targetDevice, clientDeviceName, clientDeviceId)
            }

            is JellyfinClient.TvClockOutcome.AuthExpired -> {
                handleAuthExpired(expectedGen, serverUrl, token)
            }

            is JellyfinClient.TvClockOutcome.Refused -> {
                synchronized(lock) {
                    if (closed || expectedGen != generation) return
                    applyDecisionLocked(engine.reset())
                    cachedItemId = null
                    cachedRawMutes = emptyList()
                    lastHealthyPollElapsedMs = 0L
                    updateTickScheduleLocked()
                    LiveMuteBridge.liveStatus = if (clockOutcome.code == "NoActiveSession") {
                        "Watching $targetDevice"
                    } else {
                        clockOutcome.message
                    }
                    scheduleNextPollLocked(POLL_IDLE_MS, expectedGen)
                }
            }

            is JellyfinClient.TvClockOutcome.TransientError -> {
                handleTransientPollError(expectedGen)
            }
        }
    }

    private fun runLegacySessionsFallback(
        expectedGen: Long,
        serverUrl: String,
        token: String,
        targetDevice: String,
        clientDeviceName: String,
        clientDeviceId: String,
    ) {
        var userId: String?
        synchronized(lock) {
            if (closed || expectedGen != generation) return
            userId = if (cachedServerUrl == serverUrl) cachedUserId else null
        }
        if (userId == null) {
            when (val idOutcome = client.fetchMarkingIdentity(serverUrl, token, clientDeviceName, clientDeviceId)) {
                is JellyfinClient.MarkingIdentityOutcome.Ok -> {
                    userId = idOutcome.identity.userId
                    synchronized(lock) {
                        if (closed || expectedGen != generation) return
                        cachedServerUrl = serverUrl
                        cachedUserId = userId
                    }
                }
                is JellyfinClient.MarkingIdentityOutcome.AuthExpired -> {
                    handleAuthExpired(expectedGen, serverUrl, token)
                    return
                }
                else -> {
                    handleTransientPollError(expectedGen)
                    return
                }
            }
        }

        val pollStartElapsed = SystemClock.elapsedRealtime()
        val sessOutcome = client.fetchActivePlayback(
            serverUrl = serverUrl,
            token = token,
            userId = userId!!,
            targetDeviceName = targetDevice,
            clientDeviceName = clientDeviceName,
            clientDeviceId = clientDeviceId,
        )
        when (sessOutcome) {
            is JellyfinClient.ActivePlaybackOutcome.Found -> {
                val pollEndElapsed = SystemClock.elapsedRealtime()
                val rttMs = maxOf(0L, pollEndElapsed - pollStartElapsed)
                val snap = sessOutcome.snapshot
                handleFoundPlayback(
                    expectedGen = expectedGen,
                    serverUrl = serverUrl,
                    token = token,
                    itemId = snap.itemId,
                    viewerId = null,
                    itemName = snap.itemName,
                    positionMs = snap.atMs,
                    paused = snap.paused,
                    runtimeMs = snap.runtimeMs,
                    anchorElapsedMs = pollStartElapsed + (rttMs / 2L),
                    rttMs = rttMs,
                    clientDeviceName = clientDeviceName,
                    clientDeviceId = clientDeviceId,
                )
            }
            is JellyfinClient.ActivePlaybackOutcome.AuthExpired -> handleAuthExpired(expectedGen, serverUrl, token)
            is JellyfinClient.ActivePlaybackOutcome.Refused -> {
                synchronized(lock) {
                    if (closed || expectedGen != generation) return
                    applyDecisionLocked(engine.reset())
                    cachedItemId = null
                    cachedRawMutes = emptyList()
                    lastHealthyPollElapsedMs = 0L
                    updateTickScheduleLocked()
                    LiveMuteBridge.liveStatus = if (sessOutcome.code == "NoActiveSession") "Watching $targetDevice" else sessOutcome.message
                    scheduleNextPollLocked(POLL_IDLE_MS, expectedGen)
                }
            }
            is JellyfinClient.ActivePlaybackOutcome.Error -> handleTransientPollError(expectedGen)
        }
    }

    private fun handleFoundPlayback(
        expectedGen: Long,
        serverUrl: String,
        token: String,
        itemId: String,
        viewerId: String?,
        itemName: String,
        positionMs: Long,
        paused: Boolean,
        runtimeMs: Long,
        anchorElapsedMs: Long,
        rttMs: Long,
        clientDeviceName: String,
        clientDeviceId: String,
    ) {
        val nowElapsed = SystemClock.elapsedRealtime()
        val needFetchMutes: Boolean
        synchronized(lock) {
            if (closed || expectedGen != generation) return
            // The next person may have different rules for the same movie.
            if (cachedViewerId != viewerId) {
                cachedViewerId = viewerId
                cachedItemId = null
                cachedRawMutes = emptyList()
            }
            needFetchMutes = cachedItemId != itemId || (nowElapsed - cachedMutesFetchedAtMs) >= MUTES_REFRESH_MS
        }

        if (needFetchMutes) {
            when (val muteOutcome = client.fetchItemMutes(serverUrl, token, itemId, clientDeviceName, clientDeviceId, viewerId)) {
                is JellyfinClient.ItemMutesOutcome.Ok -> {
                    synchronized(lock) {
                        if (closed || expectedGen != generation) return
                        cachedItemId = itemId
                        cachedRawMutes = muteOutcome.result.mutes
                        cachedProfileName = muteOutcome.result.profile
                        cachedMutesFetchedAtMs = SystemClock.elapsedRealtime()
                    }
                }
                is JellyfinClient.ItemMutesOutcome.AuthExpired -> {
                    handleAuthExpired(expectedGen, serverUrl, token)
                    return
                }
                is JellyfinClient.ItemMutesOutcome.Unavailable -> {
                    synchronized(lock) {
                        if (closed || expectedGen != generation) return
                        cachedItemId = itemId
                        cachedRawMutes = emptyList()
                        cachedProfileName = ""
                        cachedMutesFetchedAtMs = SystemClock.elapsedRealtime()
                    }
                }
                is JellyfinClient.ItemMutesOutcome.TransientError -> {
                    synchronized(lock) {
                        if (closed || expectedGen != generation) return
                        if (cachedItemId != itemId) {
                            cachedItemId = null
                            cachedRawMutes = emptyList()
                        }
                    }
                }
            }
        }

        synchronized(lock) {
            if (closed || expectedGen != generation || unsupportedOutput) return
            lastHealthyPollElapsedMs = SystemClock.elapsedRealtime()
            val padMs = store.liveMutePadMs
            cachedPadMs = padMs
            val spans = if (cachedItemId == itemId) {
                LiveMuteEngine.normalizeAndPadSpans(cachedRawMutes, padMs, runtimeMs)
            } else {
                emptyList()
            }

            // Reject slow RTT samples (> 1.5s) from shifting an already-valid anchor for the same item/state.
            val existingAnchor = engine.anchor
            val keepExistingClock = rttMs > MAX_ANCHOR_RTT_MS &&
                existingAnchor != null &&
                existingAnchor.itemId == itemId &&
                existingAnchor.paused == paused
            val nextAnchor = if (keepExistingClock) {
                existingAnchor
            } else {
                LiveMuteEngine.PlaybackClockAnchor(
                    itemId = itemId,
                    anchorPositionMs = positionMs,
                    anchorElapsedMs = anchorElapsedMs,
                    paused = paused,
                    runtimeMs = runtimeMs,
                )
            }

            applyDecisionLocked(engine.updatePlayback(nextAnchor, spans))
            if (!paused && spans.isNotEmpty() && !testMuteInProgress && !unsupportedOutput) {
                val mutedNow = isStreamMutedSafe()
                val decision = engine.evaluateTick(SystemClock.elapsedRealtime(), mutedNow)
                applyDecisionLocked(decision)
                if (!engine.autoMuted && store.cleanyfinOwnsMute && !mutedNow) {
                    store.cleanyfinOwnsMute = false
                }
            }
            updateTickScheduleLocked()
            if (!unsupportedOutput) {
                LiveMuteBridge.liveStatus = buildStatusSummary(itemName, cachedProfileName, spans.size, paused)
                scheduleNextPollLocked(if (paused) POLL_PAUSED_MS else POLL_PLAYING_MS, expectedGen)
            }
        }
    }

    private fun handleAuthExpired(expectedGen: Long, serverUrl: String, sentToken: String) {
        val cleared = store.clearTokenIfMatches(serverUrl, sentToken)
        synchronized(lock) {
            if (closed || expectedGen != generation) return
            if (cleared) {
                stopLocked(shutdownExecutors = false)
                LiveMuteBridge.liveStatus = "Sign in expired"
            } else {
                // A newer sign-in already replaced the expired token; resync immediately.
                scheduleNextPollLocked(200L, expectedGen)
            }
        }
    }

    private fun handleTransientPollError(expectedGen: Long) {
        synchronized(lock) {
            if (closed || expectedGen != generation) return
            val now = SystemClock.elapsedRealtime()
            val keepAnchor = engine.anchor != null &&
                lastHealthyPollElapsedMs > 0L &&
                (now - lastHealthyPollElapsedMs) < MAX_TRANSIENT_ANCHOR_AGE_MS
            if (!keepAnchor) {
                applyDecisionLocked(engine.reset())
                updateTickScheduleLocked()
                LiveMuteBridge.liveStatus = "Server unreachable, retrying"
            }
            scheduleNextPollLocked(POLL_RETRY_TRANSIENT_MS, expectedGen)
        }
    }

    private fun buildStatusSummary(itemName: String, profile: String, muteCount: Int, paused: Boolean): String {
        val stateWord = if (paused) "Paused" else "Active"
        val profilePart = if (profile.isNotBlank()) " ($profile)" else ""
        return when (muteCount) {
            0 -> "$stateWord on $itemName$profilePart, no mute marks"
            1 -> "$stateWord on $itemName$profilePart, 1 mute span"
            else -> "$stateWord on $itemName$profilePart, $muteCount mute spans"
        }
    }

    private fun isVolumeFixedSafe(): Boolean = try {
        audioManager.isVolumeFixed
    } catch (_: Exception) {
        false
    }

    private fun isStreamMutedSafe(): Boolean = try {
        audioManager.isStreamMute(AudioManager.STREAM_MUSIC)
    } catch (_: Exception) {
        false
    }

    private fun applyDecisionLocked(decision: LiveMuteEngine.MuteDecision) {
        if (testMuteInProgress && decision == LiveMuteEngine.MuteDecision.MUTE) return
        when (decision) {
            LiveMuteEngine.MuteDecision.NO_CHANGE -> Unit
            LiveMuteEngine.MuteDecision.MUTE -> {
                if (isVolumeFixedSafe()) {
                    unsupportedOutput = true
                    engine.releaseAutoMute()
                    LiveMuteBridge.liveStatus = "Unsupported TV audio (fixed/CEC volume; switch to PCM)"
                    return
                }
                // Persist crash-recovery ownership synchronously BEFORE muting so an abrupt kill/update restores sound.
                store.cleanyfinOwnsMute = true
                try {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
                } catch (_: Exception) {
                    store.cleanyfinOwnsMute = false
                    unsupportedOutput = true
                    engine.releaseAutoMute()
                    LiveMuteBridge.liveStatus = "Android refused TV mute"
                    return
                }
                // Verify the stream actually muted; on HDMI-CEC full-volume setups, Android does not set the mute flag
                // and would treat repeated ADJUST_MUTE calls as mute toggles. Stop immediately rather than toggling.
                if (!isStreamMutedSafe()) {
                    store.cleanyfinOwnsMute = false
                    unsupportedOutput = true
                    engine.releaseAutoMute()
                    LiveMuteBridge.liveStatus = "TV did not mute (likely HDMI-CEC/bitstream; switch audio to PCM)"
                }
            }
            LiveMuteEngine.MuteDecision.UNMUTE -> {
                try {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                } catch (_: Exception) {
                    // Best-effort unmute.
                }
                if (!isStreamMutedSafe()) {
                    store.cleanyfinOwnsMute = false
                }
            }
        }
    }
}
