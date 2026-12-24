package com.cleanyfin.tvcompanion

import android.content.Context
import android.media.AudioManager
import android.os.SystemClock
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * In-process bridge so MainActivity can notify the running AccessibilityService immediately
 * when the user toggles Live Profanity Muting, changes the timing cushion, or signs out.
 */
object LiveMuteBridge {
    @Volatile
    var onConfigChanged: (() -> Unit)? = null

    @Volatile
    var liveStatus: String = ""

    fun notifyConfigChanged() {
        onConfigChanged?.invoke()
    }
}

/**
 * Background playback-synced audio muter for Google TV / Android TV.
 *
 * Watches the signed-in Jellyfin user's active playback session (respecting any configured
 * target device filter), fetches that viewer's filtered mute spans from
 * `/Cleanyfin/marking/items/{itemId}/mutes`, interpolates playback position on the monotonic
 * `SystemClock.elapsedRealtime()` clock, and mutes Android's `STREAM_MUSIC` over marked spans
 * without popping up Android's system volume HUD (flag = 0).
 *
 * Hardware caveat: Android `AudioManager` mutes decoded PCM audio cleanly, while raw HDMI
 * bitstream passthrough (Dolby Digital / Atmos / DTS) cannot be silenced by Android itself.
 */
class TvLiveMuteController(
    context: Context,
    private val store: SecureTokenStore,
    private val client: JellyfinClient,
) {
    companion object {
        private const val POLL_PLAYING_MS = 2_500L
        private const val POLL_IDLE_MS = 6_000L
        private const val TICK_INTERVAL_MS = 40L
        private const val MUTES_REFRESH_MS = 60_000L
    }

    private val audioManager = context.applicationContext.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val engine = LiveMuteEngine()
    private val lock = Any()

    private var scheduler: ScheduledExecutorService? = null
    private var pollFuture: ScheduledFuture<*>? = null
    private var tickFuture: ScheduledFuture<*>? = null

    private var cachedUserId: String? = null
    private var cachedServerUrl: String? = null
    private var cachedItemId: String? = null
    private var cachedRawMutes: List<LiveMuteEngine.MuteSpan> = emptyList()
    private var cachedProfileName: String = ""
    private var cachedMutesFetchedAtMs: Long = 0L
    private var cachedPadMs: Long = -1L

    fun syncWithConfig() {
        synchronized(lock) {
            val enabled = store.liveMuteEnabled && store.hasStoredTokenFor(store.serverUrl)
            if (!enabled) {
                stopLocked(shutdownScheduler = false)
                LiveMuteBridge.liveStatus = if (store.liveMuteEnabled) "Waiting for sign-in" else "Off"
                return
            }

            // Re-apply padding immediately if the user changed the cushion while a movie is playing.
            val currentPad = store.liveMutePadMs
            if (cachedPadMs != currentPad && cachedItemId != null) {
                cachedPadMs = currentPad
                val runtime = engine.anchor?.runtimeMs ?: 0L
                val padded = LiveMuteEngine.normalizeAndPadSpans(cachedRawMutes, currentPad, runtime)
                applyDecisionLocked(engine.updatePlayback(engine.anchor, padded))
                updateTickScheduleLocked()
            }

            if (scheduler == null || scheduler!!.isShutdown) {
                scheduler = Executors.newSingleThreadScheduledExecutor { r ->
                    Thread(r, "cleanyfin-tv-mute").apply { isDaemon = true }
                }
            }
            if (pollFuture == null || pollFuture!!.isCancelled || pollFuture!!.isDone) {
                LiveMuteBridge.liveStatus = "Watching for playback"
                scheduleNextPollLocked(delayMs = 200L)
            }
        }
    }

    fun stopAndRestoreAudio() {
        synchronized(lock) {
            stopLocked(shutdownScheduler = true)
            LiveMuteBridge.liveStatus = "Off"
        }
    }

    private fun stopLocked(shutdownScheduler: Boolean) {
        pollFuture?.cancel(false)
        pollFuture = null
        tickFuture?.cancel(false)
        tickFuture = null
        applyDecisionLocked(engine.reset())
        cachedUserId = null
        cachedServerUrl = null
        cachedItemId = null
        cachedRawMutes = emptyList()
        cachedProfileName = ""
        cachedMutesFetchedAtMs = 0L
        cachedPadMs = -1L
        if (shutdownScheduler) {
            scheduler?.shutdownNow()
            scheduler = null
        }
    }

    private fun scheduleNextPollLocked(delayMs: Long) {
        pollFuture?.cancel(false)
        val exec = scheduler ?: return
        if (exec.isShutdown) return
        pollFuture = exec.schedule({ runPollSafe() }, delayMs, TimeUnit.MILLISECONDS)
    }

    private fun updateTickScheduleLocked() {
        val active = engine.anchor != null && !engine.anchor!!.paused && engine.activeSpans.isNotEmpty()
        if (active) {
            if (tickFuture == null || tickFuture!!.isCancelled || tickFuture!!.isDone) {
                val exec = scheduler ?: return
                if (!exec.isShutdown) {
                    tickFuture = exec.scheduleWithFixedDelay(
                        { runTickSafe() },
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

    private fun runTickSafe() {
        synchronized(lock) {
            if (!store.liveMuteEnabled) {
                stopLocked(shutdownScheduler = false)
                return
            }
            val currentlyMuted = isStreamMutedSafe()
            val decision = engine.evaluateTick(SystemClock.elapsedRealtime(), currentlyMuted)
            applyDecisionLocked(decision)
        }
    }

    private fun runPollSafe() {
        val serverUrl = store.serverUrl
        if (!store.liveMuteEnabled || !store.hasStoredTokenFor(serverUrl)) {
            synchronized(lock) {
                stopLocked(shutdownScheduler = false)
                LiveMuteBridge.liveStatus = if (store.liveMuteEnabled) "Waiting for sign-in" else "Off"
            }
            return
        }
        val token = store.loadToken(serverUrl)
        if (token.isNullOrBlank()) {
            synchronized(lock) {
                stopLocked(shutdownScheduler = false)
                LiveMuteBridge.liveStatus = "Sign in again"
            }
            return
        }

        val deviceNameFilter = store.targetDeviceName.ifBlank { null }
        val clientDeviceName = store.clientDeviceName()
        val clientDeviceId = store.getOrCreateDeviceId()

        // Resolve userId once per serverUrl (cached in memory).
        var userId: String?
        synchronized(lock) {
            userId = if (cachedServerUrl == serverUrl) cachedUserId else null
        }
        if (userId == null) {
            when (val idOutcome = client.fetchMarkingIdentity(serverUrl, token, clientDeviceName, clientDeviceId)) {
                is JellyfinClient.MarkingIdentityOutcome.Ok -> {
                    userId = idOutcome.identity.userId
                    synchronized(lock) {
                        cachedServerUrl = serverUrl
                        cachedUserId = userId
                    }
                }
                is JellyfinClient.MarkingIdentityOutcome.AuthExpired -> {
                    store.clearToken()
                    synchronized(lock) {
                        stopLocked(shutdownScheduler = false)
                        LiveMuteBridge.liveStatus = "Sign in expired"
                    }
                    return
                }
                else -> {
                    synchronized(lock) {
                        applyDecisionLocked(engine.releaseAutoMute())
                        updateTickScheduleLocked()
                        LiveMuteBridge.liveStatus = "Server unreachable"
                        scheduleNextPollLocked(POLL_IDLE_MS)
                    }
                    return
                }
            }
        }

        val pollElapsedMs = SystemClock.elapsedRealtime()
        val sessOutcome = client.fetchActivePlayback(
            serverUrl = serverUrl,
            token = token,
            userId = userId!!,
            targetDeviceName = deviceNameFilter,
            clientDeviceName = clientDeviceName,
            clientDeviceId = clientDeviceId,
        )

        when (sessOutcome) {
            is JellyfinClient.ActivePlaybackOutcome.Found -> {
                val snap = sessOutcome.snapshot
                val nowElapsed = SystemClock.elapsedRealtime()
                // Anchor to midpoint of request round-trip to minimize LAN latency bias.
                val anchorElapsed = pollElapsedMs + ((nowElapsed - pollElapsedMs) / 2L)

                val needFetchMutes: Boolean
                synchronized(lock) {
                    needFetchMutes = cachedItemId != snap.itemId ||
                        (nowElapsed - cachedMutesFetchedAtMs) >= MUTES_REFRESH_MS
                }

                if (needFetchMutes) {
                    when (val muteOutcome = client.fetchItemMutes(serverUrl, token, snap.itemId, clientDeviceName, clientDeviceId)) {
                        is JellyfinClient.ItemMutesOutcome.Ok -> {
                            synchronized(lock) {
                                cachedItemId = snap.itemId
                                cachedRawMutes = muteOutcome.result.mutes
                                cachedProfileName = muteOutcome.result.profile
                                cachedMutesFetchedAtMs = SystemClock.elapsedRealtime()
                            }
                        }
                        is JellyfinClient.ItemMutesOutcome.AuthExpired -> {
                            store.clearToken()
                            synchronized(lock) {
                                stopLocked(shutdownScheduler = false)
                                LiveMuteBridge.liveStatus = "Sign in expired"
                            }
                            return
                        }
                        is JellyfinClient.ItemMutesOutcome.Unavailable -> {
                            synchronized(lock) {
                                cachedItemId = snap.itemId
                                cachedRawMutes = emptyList()
                                cachedProfileName = ""
                                cachedMutesFetchedAtMs = SystemClock.elapsedRealtime()
                            }
                        }
                        is JellyfinClient.ItemMutesOutcome.TransientError -> {
                            // Keep prior mutes for same item; if new item, stay empty until next poll.
                            synchronized(lock) {
                                if (cachedItemId != snap.itemId) {
                                    cachedItemId = null
                                    cachedRawMutes = emptyList()
                                }
                            }
                        }
                    }
                }

                synchronized(lock) {
                    val padMs = store.liveMutePadMs
                    cachedPadMs = padMs
                    val spans = if (cachedItemId == snap.itemId) {
                        LiveMuteEngine.normalizeAndPadSpans(cachedRawMutes, padMs, snap.runtimeMs)
                    } else {
                        emptyList()
                    }
                    val anchor = LiveMuteEngine.PlaybackClockAnchor(
                        itemId = snap.itemId,
                        anchorPositionMs = snap.atMs,
                        anchorElapsedMs = anchorElapsed,
                        paused = snap.paused,
                        runtimeMs = snap.runtimeMs,
                    )
                    applyDecisionLocked(engine.updatePlayback(anchor, spans))
                    if (!snap.paused && spans.isNotEmpty()) {
                        val decision = engine.evaluateTick(SystemClock.elapsedRealtime(), isStreamMutedSafe())
                        applyDecisionLocked(decision)
                    }
                    updateTickScheduleLocked()
                    LiveMuteBridge.liveStatus = buildStatusSummary(snap.itemName, cachedProfileName, spans.size, snap.paused)
                    scheduleNextPollLocked(if (snap.paused) POLL_IDLE_MS else POLL_PLAYING_MS)
                }
            }

            is JellyfinClient.ActivePlaybackOutcome.AuthExpired -> {
                store.clearToken()
                synchronized(lock) {
                    stopLocked(shutdownScheduler = false)
                    LiveMuteBridge.liveStatus = "Sign in expired"
                }
            }

            else -> {
                synchronized(lock) {
                    applyDecisionLocked(engine.reset())
                    cachedItemId = null
                    cachedRawMutes = emptyList()
                    updateTickScheduleLocked()
                    LiveMuteBridge.liveStatus = "Waiting for playback"
                    scheduleNextPollLocked(POLL_IDLE_MS)
                }
            }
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

    private fun isStreamMutedSafe(): Boolean = try {
        audioManager.isStreamMute(AudioManager.STREAM_MUSIC)
    } catch (_: Exception) {
        false
    }

    private fun applyDecisionLocked(decision: LiveMuteEngine.MuteDecision) {
        when (decision) {
            LiveMuteEngine.MuteDecision.NO_CHANGE -> Unit
            LiveMuteEngine.MuteDecision.MUTE -> {
                try {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
                } catch (_: Exception) {
                    // Best-effort mute on devices that restrict volume control.
                }
            }
            LiveMuteEngine.MuteDecision.UNMUTE -> {
                try {
                    audioManager.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                } catch (_: Exception) {
                    // Best-effort unmute.
                }
            }
        }
    }
}
