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
 * spare remote button without reading screen contents or stealing focus from Wholphin.
 *
 * - Single press: quiet mark (mode="mark"), shows "✓ Marked" after server ack.
 * - Long press: mark + 3-minute phone handoff (mode="both"), shows "✓ Open Cleanyfin on your phone".
 */
class QuickMarkAccessibilityService : AccessibilityService() {
    companion object {
        private const val TRANSIENT_RETRY_DELAY_MS = 1_000L
        private const val MAX_RETRY_AGE_MS = 3_000L
    }

    private lateinit var store: SecureTokenStore
    private lateinit var overlay: CornerOverlay
    private val client = JellyfinClient()
    private val tracker = KeyPressTracker()
    private val mainHandler = Handler(Looper.getMainLooper())
    private val executor = Executors.newSingleThreadExecutor()
    private var longPressRunnable: Runnable? = null

    override fun onServiceConnected() {
        super.onServiceConnected()
        store = SecureTokenStore(this)
        overlay = CornerOverlay(this)
        BindingCaptureState.isServiceConnected.set(true)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // Deliberately unused: we never inspect window contents or UI events.
    }

    override fun onInterrupt() {
        cancelLongPressTimer()
        tracker.reset()
    }

    override fun onDestroy() {
        BindingCaptureState.isServiceConnected.set(false)
        cancelLongPressTimer()
        tracker.reset()
        if (::overlay.isInitialized) {
            overlay.dismiss()
        }
        executor.shutdownNow()
        super.onDestroy()
    }

    override fun onKeyEvent(event: KeyEvent?): Boolean {
        if (event == null || !::store.isInitialized) return false
        if (BindingCaptureState.isCapturing.get()) {
            val code = event.keyCode
            val scan = event.scanCode
            if (code == KeyEvent.KEYCODE_BACK) {
                if (event.action == KeyEvent.ACTION_DOWN) {
                    mainHandler.post { BindingCaptureState.onCapturedKey?.invoke(code, scan) }
                }
                return true
            }
            // Intercept hardware shortcut keys (such as the Star button) before SystemUI steals them,
            // while letting DPAD/Back/etc. report as reserved without launching external apps.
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
                    dispatchQuickCapture(mode = "mark", triggeredAtMs = now)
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
                dispatchQuickCapture(mode = "both", triggeredAtMs = SystemClock.uptimeMillis())
            }
        }
        longPressRunnable = runnable
        mainHandler.postDelayed(runnable, tracker.longPressMs)
    }

    private fun cancelLongPressTimer() {
        longPressRunnable?.let { mainHandler.removeCallbacks(it) }
        longPressRunnable = null
    }

    private fun dispatchQuickCapture(mode: String, triggeredAtMs: Long) {
        executor.execute {
            val serverUrl = store.serverUrl
            val token = store.loadToken(serverUrl)
            if (serverUrl.isBlank() || token.isNullOrBlank()) {
                overlay.show("Sign in again in Cleanyfin TV", isError = true)
                return@execute
            }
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
            )

            // One bounded retry on a brief Wi-Fi blip while the moment is still fresh (<6s).
            if (outcome is JellyfinClient.QuickCaptureOutcome.TransientError &&
                (SystemClock.uptimeMillis() - triggeredAtMs) < MAX_RETRY_AGE_MS
            ) {
                try {
                    Thread.sleep(TRANSIENT_RETRY_DELAY_MS)
                } catch (_: InterruptedException) {
                    return@execute
                }
                if ((SystemClock.uptimeMillis() - triggeredAtMs) < MAX_RETRY_AGE_MS) {
                    outcome = client.quickCapture(
                        serverUrl = serverUrl,
                        token = token,
                        mode = mode,
                        targetDeviceName = deviceNameFilter,
                        clientDeviceName = clientDeviceName,
                        clientDeviceId = clientDeviceId,
                    )
                }
            }

            when (outcome) {
                is JellyfinClient.QuickCaptureOutcome.Marked,
                is JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
                -> overlay.show("\u2713 Marked for review", isError = false, durationMs = CornerOverlay.DEFAULT_DURATION_MS)

                is JellyfinClient.QuickCaptureOutcome.HandoffArmed ->
                    overlay.show("\u2713 Open Cleanyfin on your phone", isError = false, durationMs = CornerOverlay.HANDOFF_DURATION_MS)

                is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                    store.clearToken()
                    overlay.show("Sign in again in Cleanyfin TV", isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
                }

                is JellyfinClient.QuickCaptureOutcome.Refused ->
                    overlay.show(outcome.message, isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)

                is JellyfinClient.QuickCaptureOutcome.TransientError ->
                    overlay.show(outcome.message, isError = true, durationMs = CornerOverlay.HANDOFF_DURATION_MS)
            }
        }
    }
}
