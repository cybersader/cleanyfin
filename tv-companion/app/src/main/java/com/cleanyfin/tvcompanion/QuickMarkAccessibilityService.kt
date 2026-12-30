package com.cleanyfin.tvcompanion

import android.accessibilityservice.AccessibilityService
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.KeyEvent
import android.view.accessibility.AccessibilityEvent
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Shared in-process bridge so MainActivity's "Pick remote button" wizard can receive
 * system-intercepted remote keys (such as the onn. 4K Pro Star button) directly from
 * QuickMarkAccessibilityService before Android TV's default shortcut handler steals them.
 */
object BindingCaptureState {
    val isCapturing = AtomicBoolean(false)
    val isServiceConnected = AtomicBoolean(false)

    @Volatile
    var onCapturedKey: ((keyCode: Int, scanCode: Int) -> Unit)? = null
}

/**
 * Minimal Android TV AccessibilityService that intercepts ONLY the user's chosen
 * spare remote button without reading screen contents.
 *
 * Trigger modes (configured in Cleanyfin TV):
 * - Quick Menu (default): single press toggles a compact D-pad overlay modal over Jellyfin TV
 *   or Wholphin (Mark moment, Start/Stop scene, Quick tags, Open on Phone QR); hold opens the
 *   modal straight to the phone QR panel and arms the 3-minute phone handoff.
 * - Silent Instant Mark: single press marks silently with a corner pill; hold opens the Quick Menu.
 */
class QuickMarkAccessibilityService : AccessibilityService() {
    companion object {
        private const val TRANSIENT_RETRY_DELAY_MS = 1_000L
        private const val MAX_RETRY_AGE_MS = 3_000L
    }

    private data class OpenSceneSpan(
        val serverRef: String,
        val actor: String,
        val itemId: String,
        val startAtMs: Long,
        val startReportAgeMs: Long,
        val categoryId: String? = null,
        val categoryLabel: String? = null,
    )

    private lateinit var store: SecureTokenStore
    private lateinit var overlay: CornerOverlay
    private lateinit var modal: QuickMarkModalOverlay
    private lateinit var liveMuteController: TvLiveMuteController
    private val client = JellyfinClient()
    private val tracker = KeyPressTracker()
    private val mainHandler = Handler(Looper.getMainLooper())
    private val executor = Executors.newSingleThreadExecutor()
    private var longPressRunnable: Runnable? = null

    @Volatile
    private var openSpan: OpenSceneSpan? = null
    private val spanInFlight = AtomicBoolean(false)
    private var dismissOnNextTriggerUp: Boolean = false

    override fun onServiceConnected() {
        super.onServiceConnected()
        store = SecureTokenStore(this)
        overlay = CornerOverlay(this)
        modal = QuickMarkModalOverlay(this)
        liveMuteController = TvLiveMuteController(this, store, client)
        LiveMuteBridge.onConfigChanged = { liveMuteController.syncWithConfig() }
        LiveMuteBridge.onRunMuteTest = { onStarted, onFinished ->
            liveMuteController.runMuteTest(onStarted, onFinished)
        }
        liveMuteController.syncWithConfig()
        BindingCaptureState.isServiceConnected.set(true)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // Deliberately unused: we never inspect window contents or UI events.
    }

    override fun onInterrupt() {
        cancelLongPressTimer()
        tracker.reset()
        dismissOnNextTriggerUp = false
        if (::modal.isInitialized) modal.dismiss()
        // Keep liveMuteController running across transient accessibility interrupts (onDestroy handles teardown).
    }

    override fun onDestroy() {
        BindingCaptureState.isServiceConnected.set(false)
        LiveMuteBridge.onConfigChanged = null
        LiveMuteBridge.onRunMuteTest = null
        cancelLongPressTimer()
        tracker.reset()
        dismissOnNextTriggerUp = false
        if (::liveMuteController.isInitialized) liveMuteController.destroy()
        if (::modal.isInitialized) modal.dismiss()
        if (::overlay.isInitialized) overlay.dismiss()
        executor.shutdownNow()
        super.onDestroy()
    }

    override fun onKeyEvent(event: KeyEvent?): Boolean {
        if (event == null || !::store.isInitialized) return false
        if (BindingCaptureState.isCapturing.get()) {
            val code = event.keyCode
            val scan = event.scanCode
            if (event.action == KeyEvent.ACTION_DOWN) {
                mainHandler.post { BindingCaptureState.onCapturedKey?.invoke(code, scan) }
            }
            return true
        }

        val boundKey = store.triggerKeyCode
        val boundScan = store.triggerScanCode
        if (!KeyBindingPolicy.matchesTrigger(event.keyCode, event.scanCode, boundKey, boundScan)) {
            return false
        }
        // Only hijack the spare button when configured and a token is stored (fast main-thread check, no Keystore IPC).
        val serverUrl = store.serverUrl
        if (!store.hasStoredTokenFor(serverUrl)) {
            return false
        }

        // Pressing the bound button again AFTER the Quick Menu is already open closes it cleanly,
        // while releasing the same hold that just opened the menu must NOT immediately close it.
        if (::modal.isInitialized && modal.isShowing) {
            return when (event.action) {
                KeyEvent.ACTION_DOWN -> {
                    if (event.repeatCount == 0) {
                        dismissOnNextTriggerUp = true
                    }
                    true
                }

                KeyEvent.ACTION_UP -> {
                    cancelLongPressTimer()
                    tracker.reset()
                    if (dismissOnNextTriggerUp) {
                        dismissOnNextTriggerUp = false
                        modal.dismiss()
                    }
                    true
                }

                else -> true
            }
        }
        dismissOnNextTriggerUp = false

        val now = SystemClock.uptimeMillis()
        return when (event.action) {
            KeyEvent.ACTION_DOWN -> {
                val res = tracker.onKeyDown(event.repeatCount, now)
                if (res.scheduleLongPressTimer) {
                    scheduleLongPressTimer(res.generation)
                }
                res.consumed
            }

            KeyEvent.ACTION_UP -> {
                cancelLongPressTimer()
                val canceled = (event.flags and KeyEvent.FLAG_CANCELED) != 0
                val action = tracker.onKeyUp(canceled, now)
                if (action == KeyPressTracker.PressAction.SINGLE_PRESS) {
                    if (store.triggerMode == SecureTokenStore.MODE_INSTANT) {
                        dispatchQuickCapture(mode = "mark", category = null, categoryLabel = null, triggeredAtMs = now)
                    } else {
                        openQuickModal(expandQrInitially = false)
                    }
                }
                true
            }

            else -> false
        }
    }

    private fun scheduleLongPressTimer(generation: Long) {
        cancelLongPressTimer()
        val runnable = Runnable {
            val action = tracker.onLongPressTimeout(generation, SystemClock.uptimeMillis())
            if (action == KeyPressTracker.PressAction.LONG_PRESS) {
                if (store.triggerMode == SecureTokenStore.MODE_INSTANT) {
                    openQuickModal(expandQrInitially = false)
                } else {
                    openQuickModal(expandQrInitially = true)
                    dispatchPhoneQrHandoff(SystemClock.uptimeMillis())
                }
            }
        }
        longPressRunnable = runnable
        mainHandler.postDelayed(runnable, tracker.longPressMs)
    }

    private fun cancelLongPressTimer() {
        longPressRunnable?.let { mainHandler.removeCallbacks(it) }
        longPressRunnable = null
    }

    private fun currentSpanDisplay(): QuickMarkModalOverlay.SpanDisplay? {
        val span = openSpan ?: return null
        return QuickMarkModalOverlay.SpanDisplay(
            startFormatted = JellyfinClient.formatTimestampMs(span.startAtMs),
            categoryLabel = span.categoryLabel,
        )
    }

    private fun openQuickModal(expandQrInitially: Boolean) {
        val serverUrl = store.serverUrl.trimEnd('/')
        if (serverUrl.isBlank()) return
        dismissOnNextTriggerUp = false
        val phoneUrl = "$serverUrl/cleanyfin"
        modal.show(
            phoneUrl = phoneUrl,
            openSpan = currentSpanDisplay(),
            expandQrInitially = expandQrInitially,
            callbacks = QuickMarkModalOverlay.Callbacks(
                onMarkMoment = {
                    modal.dismiss()
                    dispatchQuickCapture(
                        mode = "mark",
                        category = null,
                        categoryLabel = null,
                        triggeredAtMs = SystemClock.uptimeMillis(),
                    )
                },
                onToggleSpan = {
                    dispatchToggleSpan()
                },
                onCancelSpan = {
                    openSpan = null
                    modal.updateSpanState(null)
                    overlay.show("Open scene cancelled", isError = false, durationMs = CornerOverlay.DEFAULT_DURATION_MS)
                },
                onTagCategory = { catId, catLabel ->
                    val existing = openSpan
                    if (existing != null) {
                        openSpan = existing.copy(categoryId = catId, categoryLabel = catLabel)
                        modal.updateSpanState(currentSpanDisplay())
                    } else {
                        modal.dismiss()
                        dispatchQuickCapture(
                            mode = "mark",
                            category = catId,
                            categoryLabel = catLabel,
                            triggeredAtMs = SystemClock.uptimeMillis(),
                        )
                    }
                },
                onOpenPhoneQr = {
                    dispatchPhoneQrHandoff(SystemClock.uptimeMillis())
                },
                onDismissed = {
                    dismissOnNextTriggerUp = false
                },
            ),
        )
    }

    private fun dispatchPhoneQrHandoff(triggeredAtMs: Long) {
        executor.execute {
            val serverUrl = store.serverUrl
            val token = store.loadToken(serverUrl)
            if (serverUrl.isBlank() || token.isNullOrBlank()) {
                modal.updateQrStatus("Sign in again in Cleanyfin TV", isError = true)
                return@execute
            }
            val outcome = runQuickCaptureWithRetry(
                serverUrl = serverUrl,
                token = token,
                mode = "both",
                category = null,
                triggeredAtMs = triggeredAtMs,
            )
            when (outcome) {
                is JellyfinClient.QuickCaptureOutcome.HandoffArmed -> {
                    val atText = outcome.atMs?.let { " ${JellyfinClient.formatTimestampMs(it)}" }.orEmpty()
                    modal.updateQrStatus("Scan to mark or edit$atText on your phone", isError = false)
                }

                is JellyfinClient.QuickCaptureOutcome.Marked,
                is JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
                -> modal.updateQrStatus("Marked. Scan to continue on your phone.", isError = false)

                is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                    openSpan = null
                    store.clearToken()
                    modal.updateQrStatus("Sign in again in Cleanyfin TV", isError = true)
                }

                is JellyfinClient.QuickCaptureOutcome.Refused -> {
                    if (outcome.code == "NoActiveSession") {
                        // Still show the scannable QR cleanly when nothing is playing yet.
                        modal.updateQrStatus("Scan to mark scenes from your phone", isError = false)
                    } else {
                        modal.updateQrStatus(outcome.message, isError = true)
                    }
                }

                is JellyfinClient.QuickCaptureOutcome.TransientError ->
                    modal.updateQrStatus("Scan to open on phone (server busy)", isError = true)
            }
        }
    }

    private fun dispatchToggleSpan() {
        if (!spanInFlight.compareAndSet(false, true)) return
        modal.updateStatus("Checking playback...", isError = false)
        executor.execute {
            try {
                val serverUrl = store.serverUrl
                val token = store.loadToken(serverUrl)
                if (serverUrl.isBlank() || token.isNullOrBlank()) {
                    openSpan = null
                    modal.dismiss()
                    overlay.show("Sign in again in Cleanyfin TV", isError = true)
                    return@execute
                }
                val deviceNameFilter = store.targetDeviceName.ifBlank { null }
                val clientDeviceName = store.clientDeviceName()
                val clientDeviceId = store.getOrCreateDeviceId()

                val idOutcome = client.fetchMarkingIdentity(serverUrl, token, clientDeviceName, clientDeviceId)
                val identity = when (idOutcome) {
                    is JellyfinClient.MarkingIdentityOutcome.Ok -> idOutcome.identity
                    is JellyfinClient.MarkingIdentityOutcome.AuthExpired -> {
                        openSpan = null
                        store.clearToken()
                        modal.dismiss()
                        overlay.show("Sign in again in Cleanyfin TV", isError = true)
                        return@execute
                    }
                    is JellyfinClient.MarkingIdentityOutcome.Refused -> {
                        modal.updateStatus(idOutcome.message, isError = true)
                        return@execute
                    }
                    is JellyfinClient.MarkingIdentityOutcome.TransientError -> {
                        modal.updateStatus(idOutcome.message, isError = true)
                        return@execute
                    }
                }
                if (!identity.mayMark) {
                    modal.updateStatus("Not allowed to mark in this household", isError = true)
                    return@execute
                }

                val sessOutcome = client.fetchActivePlayback(
                    serverUrl = serverUrl,
                    token = token,
                    userId = identity.userId,
                    targetDeviceName = deviceNameFilter,
                    clientDeviceName = clientDeviceName,
                    clientDeviceId = clientDeviceId,
                    anyViewer = store.followAnyViewer,
                    isAdmin = identity.isAdmin,
                )
                val snap = when (sessOutcome) {
                    is JellyfinClient.ActivePlaybackOutcome.Found -> sessOutcome.snapshot
                    is JellyfinClient.ActivePlaybackOutcome.AuthExpired -> {
                        openSpan = null
                        store.clearToken()
                        modal.dismiss()
                        overlay.show("Sign in again in Cleanyfin TV", isError = true)
                        return@execute
                    }
                    is JellyfinClient.ActivePlaybackOutcome.Refused -> {
                        modal.updateStatus(refusalText(sessOutcome.code, sessOutcome.message), isError = true)
                        return@execute
                    }
                    is JellyfinClient.ActivePlaybackOutcome.Error -> {
                        modal.updateStatus(sessOutcome.message, isError = true)
                        return@execute
                    }
                }

                val existing = openSpan
                if (existing == null ||
                    existing.itemId != snap.itemId ||
                    existing.serverRef != identity.serverRef ||
                    existing.actor != identity.actor
                ) {
                    val switched = existing != null &&
                        (existing.itemId != snap.itemId || existing.serverRef != identity.serverRef || existing.actor != identity.actor)
                    openSpan = OpenSceneSpan(
                        serverRef = identity.serverRef,
                        actor = identity.actor,
                        itemId = snap.itemId,
                        startAtMs = snap.atMs,
                        startReportAgeMs = snap.reportAgeMs,
                    )
                    modal.dismiss()
                    val startFmt = JellyfinClient.formatTimestampMs(snap.atMs)
                    val msg = if (switched) "Video changed — scene started at $startFmt" else "Scene started at $startFmt"
                    overlay.show(msg, isError = false, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
                    return@execute
                }

                if (snap.atMs < existing.startAtMs) {
                    val curFmt = JellyfinClient.formatTimestampMs(snap.atMs)
                    val startFmt = JellyfinClient.formatTimestampMs(existing.startAtMs)
                    modal.updateStatus("Current time ($curFmt) is before start ($startFmt)", isError = true)
                    return@execute
                }

                val outcome = client.submitSpanCapture(
                    serverUrl = serverUrl,
                    token = token,
                    serverRef = existing.serverRef,
                    actor = existing.actor,
                    startItemId = existing.itemId,
                    startAtMs = existing.startAtMs,
                    startReportAgeMs = existing.startReportAgeMs,
                    end = snap,
                    category = existing.categoryId,
                    clientDeviceName = clientDeviceName,
                    clientDeviceId = clientDeviceId,
                )
                when (outcome) {
                    is JellyfinClient.QuickCaptureOutcome.Marked,
                    is JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
                    -> {
                        openSpan = null
                        modal.dismiss()
                        val startFmt = JellyfinClient.formatTimestampMs(existing.startAtMs)
                        val endFmt = JellyfinClient.formatTimestampMs(maxOf(existing.startAtMs + 1L, snap.atMs))
                        val tagPart = existing.categoryLabel?.let { " ($it)" }.orEmpty()
                        overlay.show("\u2713 Scene $startFmt to $endFmt saved$tagPart", isError = false, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
                    }

                    is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                        openSpan = null
                        store.clearToken()
                        modal.dismiss()
                        overlay.show("Sign in again in Cleanyfin TV", isError = true)
                    }

                    is JellyfinClient.QuickCaptureOutcome.Refused ->
                        modal.updateStatus(outcome.message, isError = true)

                    is JellyfinClient.QuickCaptureOutcome.TransientError ->
                        modal.updateStatus(outcome.message, isError = true)

                    is JellyfinClient.QuickCaptureOutcome.HandoffArmed -> {
                        openSpan = null
                        modal.dismiss()
                        overlay.show("\u2713 Scene saved for review", isError = false, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
                    }
                }
            } finally {
                spanInFlight.set(false)
            }
        }
    }

    private fun dispatchQuickCapture(
        mode: String,
        category: String?,
        categoryLabel: String?,
        triggeredAtMs: Long,
    ) {
        executor.execute {
            val serverUrl = store.serverUrl
            val token = store.loadToken(serverUrl)
            if (serverUrl.isBlank() || token.isNullOrBlank()) {
                overlay.show("Sign in again in Cleanyfin TV", isError = true)
                return@execute
            }
            val outcome = runQuickCaptureWithRetry(serverUrl, token, mode, category, triggeredAtMs)
            when (outcome) {
                is JellyfinClient.QuickCaptureOutcome.Marked -> {
                    val atPart = outcome.atMs?.let { " ${JellyfinClient.formatTimestampMs(it)}" }.orEmpty()
                    val tagPart = categoryLabel?.let { " ($it)" }.orEmpty()
                    overlay.show("\u2713 Marked$atPart$tagPart for review", isError = false, durationMs = CornerOverlay.DEFAULT_DURATION_MS)
                }

                is JellyfinClient.QuickCaptureOutcome.AlreadyMarked -> {
                    val atPart = outcome.atMs?.let { " ${JellyfinClient.formatTimestampMs(it)}" }.orEmpty()
                    overlay.show("\u2713 Marked$atPart for review", isError = false, durationMs = CornerOverlay.DEFAULT_DURATION_MS)
                }

                is JellyfinClient.QuickCaptureOutcome.HandoffArmed ->
                    overlay.show("\u2713 Open Cleanyfin on your phone", isError = false, durationMs = CornerOverlay.HANDOFF_DURATION_MS)

                is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                    openSpan = null
                    store.clearToken()
                    overlay.show("Sign in again in Cleanyfin TV", isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
                }

                is JellyfinClient.QuickCaptureOutcome.Refused ->
                    overlay.show(refusalText(outcome.code, outcome.message), isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)

                is JellyfinClient.QuickCaptureOutcome.TransientError ->
                    overlay.show(outcome.message, isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
            }
        }
    }

    private fun runQuickCaptureWithRetry(
        serverUrl: String,
        token: String,
        mode: String,
        category: String?,
        triggeredAtMs: Long,
    ): JellyfinClient.QuickCaptureOutcome {
        val deviceNameFilter = store.targetDeviceName.ifBlank { null }
        val clientDeviceName = store.clientDeviceName()
        val clientDeviceId = store.getOrCreateDeviceId()

        var outcome = client.quickCapture(
            serverUrl = serverUrl,
            token = token,
            mode = mode,
            targetDeviceName = deviceNameFilter,
            clientDeviceName = clientDeviceName,
            clientDeviceId = clientDeviceId,
            category = category,
            anyViewer = store.followAnyViewer,
        )

        if (outcome is JellyfinClient.QuickCaptureOutcome.TransientError &&
            (SystemClock.uptimeMillis() - triggeredAtMs) < MAX_RETRY_AGE_MS
        ) {
            try {
                Thread.sleep(TRANSIENT_RETRY_DELAY_MS)
            } catch (_: InterruptedException) {
                return outcome
            }
            if ((SystemClock.uptimeMillis() - triggeredAtMs) < MAX_RETRY_AGE_MS) {
                outcome = client.quickCapture(
                    serverUrl = serverUrl,
                    token = token,
                    mode = mode,
                    targetDeviceName = deviceNameFilter,
                    clientDeviceName = clientDeviceName,
                    clientDeviceId = clientDeviceId,
                    category = category,
                    anyViewer = store.followAnyViewer,
                )
            }
        }
        return outcome
    }

    /** Says which TV or account Cleanyfin looked at, so a wrong setting is visible in the message itself. */
    private fun refusalText(code: String, fallback: String): String {
        if (code != "NoActiveSession") return fallback
        val tv = store.targetDeviceName
        val person = store.userName
        return when {
            store.followAnyViewer && tv.isNotBlank() -> "Nothing is playing on \"$tv\". If this TV has another name, choose it in the Cleanyfin app."
            person.isNotBlank() && tv.isNotBlank() -> "$person isn't playing anything on $tv"
            person.isNotBlank() -> "$person isn't playing anything"
            else -> fallback
        }
    }
}
