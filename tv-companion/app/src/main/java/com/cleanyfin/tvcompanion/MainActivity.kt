package com.cleanyfin.tvcompanion

import android.accessibilityservice.AccessibilityServiceInfo
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.Typeface
import android.os.Bundle
import android.provider.Settings
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.accessibility.AccessibilityManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

/**
 * Couch-friendly D-pad setup activity for Cleanyfin TV Companion.
 * Guides the user through 4 steps: Jellyfin server URL, Quick Connect sign-in,
 * spare remote button binding, and enabling the Accessibility key listener.
 */
class MainActivity : Activity() {
    private lateinit var store: SecureTokenStore
    private val client = JellyfinClient()
    private val ioExecutor: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()

    private lateinit var httpButton: Button
    private lateinit var httpsButton: Button
    private lateinit var serverUrlInput: EditText
    private lateinit var deviceFilterInput: EditText
    private lateinit var serverStatusText: TextView
    private var useHttps: Boolean = false

    private lateinit var authStatusText: TextView
    private lateinit var quickConnectCodeText: TextView
    private lateinit var signInButton: Button
    private lateinit var signOutButton: Button

    private lateinit var keyStatusText: TextView
    private lateinit var bindKeyButton: Button
    private lateinit var clearKeyButton: Button

    private lateinit var serviceStatusText: TextView
    private lateinit var openAccessibilityButton: Button
    private lateinit var testMarkButton: Button
    private lateinit var testResultText: TextView

    @Volatile
    private var pollFuture: ScheduledFuture<*>? = null
    private var pollDeadlineMs: Long = 0L
    private val authGeneration = AtomicLong(0L)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = SecureTokenStore(this)
        setContentView(buildUi())
        refreshUi()
    }

    override fun onResume() {
        super.onResume()
        refreshUi()
    }

    override fun onPause() {
        BindingCaptureState.isCapturing.set(false)
        super.onPause()
    }

    override fun onDestroy() {
        BindingCaptureState.isCapturing.set(false)
        cancelQuickConnectPoll()
        ioExecutor.shutdownNow()
        super.onDestroy()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (BindingCaptureState.isCapturing.get()) {
            if (event.action == KeyEvent.ACTION_DOWN) {
                if (event.keyCode == KeyEvent.KEYCODE_BACK) {
                    BindingCaptureState.isCapturing.set(false)
                    keyStatusText.text = "Cancelled. Current button: ${currentBoundKeyLabel()}"
                    bindKeyButton.text = "Bind Remote Button"
                    return true
                }
                if (!KeyBindingPolicy.isBindable(event.keyCode)) {
                    val label = KeyBindingPolicy.labelFor(event.keyCode, KeyEvent.keyCodeToString(event.keyCode))
                    keyStatusText.text = "$label is reserved for TV navigation or volume. Press a spare remote button (or Back to cancel)."
                    return true
                }
                store.triggerKeyCode = event.keyCode
                BindingCaptureState.isCapturing.set(false)
                bindKeyButton.text = "Bind Remote Button"
                refreshUi()
                return true
            }
            return true
        }
        return super.dispatchKeyEvent(event)
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun buildUi(): View {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#100F0D"))
            isFillViewport = true
        }
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(44), dp(28), dp(44), dp(36))
        }
        scroll.addView(root)

        root.addView(TextView(this).apply {
            text = "Cleanyfin TV Companion"
            setTextColor(Color.parseColor("#F3EFEA"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 26f)
            setTypeface(typeface, Typeface.BOLD)
        })
        root.addView(TextView(this).apply {
            text = "Single press on your spare remote button marks quietly while watching. Long press (0.7s) marks and opens Edit on your phone."
            setTextColor(Color.parseColor("#B7AEA4"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(0, dp(4), 0, dp(18))
        })

        // Step 1: Server & optional TV device filter
        val serverCard = makeCard("1. Jellyfin Server")
        val (savedHttps, savedHost) = ServerUrl.splitScheme(store.serverUrl)
        useHttps = savedHttps

        val schemeRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        httpButton = makeButton("HTTP") { setScheme(false) }
        httpsButton = makeButton("HTTPS") { setScheme(true) }
        schemeRow.addView(httpButton)
        schemeRow.addView(spaceX(10))
        schemeRow.addView(httpsButton)
        serverCard.addView(schemeRow)

        serverUrlInput = makeInput("jellyfin.local:8096 or media.example.com", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI).apply {
            setText(savedHost)
        }
        serverCard.addView(serverUrlInput)
        updateSchemeButtons()

        serverCard.addView(makeHint("Optional TV device name filter (only needed if two TVs play under your account at once):"))
        deviceFilterInput = makeInput("e.g. Living Room TV (optional)", InputType.TYPE_CLASS_TEXT).apply {
            setText(store.targetDeviceName)
        }
        serverCard.addView(deviceFilterInput)

        val saveServerBtn = makeButton("Save Server Settings") { saveServerSettings() }
        serverCard.addView(saveServerBtn)
        serverStatusText = makeStatusText()
        serverCard.addView(serverStatusText)
        root.addView(serverCard)

        // Step 2: Quick Connect
        val authCard = makeCard("2. Sign In (Quick Connect)")
        authStatusText = makeStatusText()
        authCard.addView(authStatusText)

        quickConnectCodeText = TextView(this).apply {
            setTextColor(Color.parseColor("#C9A461"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 36f)
            setTypeface(Typeface.MONOSPACE, Typeface.BOLD)
            gravity = Gravity.START
            setPadding(0, dp(6), 0, dp(6))
            visibility = View.GONE
        }
        authCard.addView(quickConnectCodeText)

        val authRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        signInButton = makeButton("Sign In with Quick Connect") { startQuickConnect() }
        signOutButton = makeButton("Sign Out") { signOut() }
        authRow.addView(signInButton)
        authRow.addView(spaceX(12))
        authRow.addView(signOutButton)
        authCard.addView(authRow)
        root.addView(authCard)

        // Step 3: Spare remote key binding
        val keyCard = makeCard("3. Spare Remote Button")
        keyStatusText = makeStatusText()
        keyCard.addView(keyStatusText)

        val keyRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        bindKeyButton = makeButton("Bind Remote Button") { toggleBindCapture() }
        clearKeyButton = makeButton("Clear") {
            BindingCaptureState.isCapturing.set(false)
            store.triggerKeyCode = KeyBindingPolicy.UNBOUND
            bindKeyButton.text = "Bind Remote Button"
            refreshUi()
        }
        keyRow.addView(bindKeyButton)
        keyRow.addView(spaceX(12))
        keyRow.addView(clearKeyButton)
        keyCard.addView(keyRow)
        root.addView(keyCard)

        // Step 4: Accessibility service & test
        val svcCard = makeCard("4. Remote Listener Service")
        serviceStatusText = makeStatusText()
        svcCard.addView(serviceStatusText)

        val svcRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        openAccessibilityButton = makeButton("Open Accessibility Settings") { openAccessibilitySettings() }
        testMarkButton = makeButton("Test Mark + Phone Handoff") { runTestQuickMark() }
        svcRow.addView(openAccessibilityButton)
        svcRow.addView(spaceX(12))
        svcRow.addView(testMarkButton)
        svcCard.addView(svcRow)

        testResultText = makeStatusText()
        svcCard.addView(testResultText)
        root.addView(svcCard)

        return scroll
    }

    private fun makeCard(title: String): LinearLayout {
        val card = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundResource(R.drawable.card_bg)
            setPadding(dp(20), dp(16), dp(20), dp(16))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(14)
            }
        }
        card.addView(TextView(this).apply {
            text = title
            setTextColor(Color.parseColor("#F3EFEA"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
            setTypeface(typeface, Typeface.BOLD)
            setPadding(0, 0, 0, dp(8))
        })
        return card
    }

    private fun makeInput(hintText: String, type: Int): EditText = EditText(this).apply {
        hint = hintText
        inputType = type
        isSingleLine = true
        setTextColor(Color.parseColor("#F3EFEA"))
        setHintTextColor(Color.parseColor("#7D746B"))
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
        setBackgroundResource(R.drawable.input_bg)
        setPadding(dp(14), dp(10), dp(14), dp(10))
        layoutParams = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT,
            LinearLayout.LayoutParams.WRAP_CONTENT,
        ).apply {
            bottomMargin = dp(10)
        }
    }

    private fun makeButton(label: String, onClick: () -> Unit): Button = Button(this).apply {
        text = label
        isAllCaps = false
        setTextColor(Color.parseColor("#F3EFEA"))
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
        setBackgroundResource(R.drawable.btn_bg)
        setPadding(dp(18), dp(10), dp(18), dp(10))
        isFocusable = true
        isFocusableInTouchMode = false
        setOnClickListener { onClick() }
    }

    private fun makeHint(msg: String): TextView = TextView(this).apply {
        text = msg
        setTextColor(Color.parseColor("#B7AEA4"))
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
        setPadding(0, dp(2), 0, dp(6))
    }

    private fun makeStatusText(): TextView = TextView(this).apply {
        setTextColor(Color.parseColor("#B7AEA4"))
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
        setPadding(0, dp(6), 0, dp(8))
    }

    private fun spaceX(dpWidth: Int): View = View(this).apply {
        layoutParams = LinearLayout.LayoutParams(dp(dpWidth), 1)
    }

    private fun currentBoundKeyLabel(): String {
        val code = store.triggerKeyCode
        return KeyBindingPolicy.labelFor(code, if (code > 0) KeyEvent.keyCodeToString(code) else null)
    }

    private fun refreshUi() {
        val url = store.serverUrl
        serverStatusText.text = when {
            url.isBlank() -> "Not configured yet."
            url.startsWith("http://", ignoreCase = true) -> "Saved: $url (local HTTP)"
            else -> "Saved: $url (HTTPS)"
        }

        val signedIn = store.hasStoredTokenFor(url)
        if (signedIn) {
            val who = store.userName.ifBlank { "Jellyfin User" }
            authStatusText.text = "Signed in as $who (token stored in Android Keystore, revocable under Jellyfin Dashboard -> Devices)."
            authStatusText.setTextColor(Color.parseColor("#A7D19B"))
            signOutButton.isEnabled = true
            quickConnectCodeText.visibility = View.GONE
        } else {
            authStatusText.text = if (pollFuture != null) {
                "Approve the code below in your Jellyfin app (Settings -> Quick Connect)."
            } else {
                "Not signed in. Uses a revocable per-user Quick Connect token, never an API key."
            }
            authStatusText.setTextColor(Color.parseColor("#B7AEA4"))
            signOutButton.isEnabled = false
        }

        if (!BindingCaptureState.isCapturing.get()) {
            keyStatusText.text = "Bound button: ${currentBoundKeyLabel()}"
            bindKeyButton.text = "Bind Remote Button"
        }
        clearKeyButton.isEnabled = store.triggerKeyCode != KeyBindingPolicy.UNBOUND

        val svcActive = isAccessibilityServiceEnabled()
        if (svcActive) {
            serviceStatusText.text = "Listener status: Active (listening only for your bound button, never reads screen content)."
            serviceStatusText.setTextColor(Color.parseColor("#A7D19B"))
        } else {
            serviceStatusText.text = "Listener status: Off. Open Accessibility Settings and turn on Cleanyfin Quick-Mark Button."
            serviceStatusText.setTextColor(Color.parseColor("#E3B76B"))
        }

        testMarkButton.isEnabled = signedIn && url.isNotBlank()
    }

    private fun isAccessibilityServiceEnabled(): Boolean {
        if (BindingCaptureState.isServiceConnected.get()) return true
        return try {
            val am = getSystemService(Context.ACCESSIBILITY_SERVICE) as? AccessibilityManager ?: return false
            val enabled = am.getEnabledAccessibilityServiceList(AccessibilityServiceInfo.FEEDBACK_ALL_MASK)
            val expectedClass = QuickMarkAccessibilityService::class.java.name
            enabled.any { info ->
                val svc = info.resolveInfo?.serviceInfo
                svc?.packageName == packageName && svc.name == expectedClass
            }
        } catch (_: Exception) {
            false
        }
    }

    private fun setScheme(https: Boolean) {
        useHttps = https
        updateSchemeButtons()
    }

    private fun updateSchemeButtons() {
        httpButton.setBackgroundResource(if (!useHttps) R.drawable.btn_active_bg else R.drawable.btn_bg)
        httpButton.setTextColor(Color.parseColor(if (!useHttps) "#1A1408" else "#F3EFEA"))
        httpButton.text = if (!useHttps) "\u2713 HTTP" else "HTTP"

        httpsButton.setBackgroundResource(if (useHttps) R.drawable.btn_active_bg else R.drawable.btn_bg)
        httpsButton.setTextColor(Color.parseColor(if (useHttps) "#1A1408" else "#F3EFEA"))
        httpsButton.text = if (useHttps) "\u2713 HTTPS" else "HTTPS"
    }

    private fun saveServerSettings(): Boolean {
        val defaultScheme = if (useHttps) "https" else "http"
        val normalized = ServerUrl.normalize(serverUrlInput.text?.toString(), defaultScheme)
        return when (normalized) {
            is ServerUrl.Result.Invalid -> {
                serverStatusText.text = normalized.reason
                serverStatusText.setTextColor(Color.parseColor("#E07B67"))
                false
            }

            is ServerUrl.Result.Valid -> {
                val (parsedHttps, parsedHost) = ServerUrl.splitScheme(normalized.normalized)
                useHttps = parsedHttps
                updateSchemeButtons()
                if (serverUrlInput.text?.toString()?.trim() != parsedHost) {
                    serverUrlInput.setText(parsedHost)
                }

                val previous = store.serverUrl
                val changedServer = previous.isNotBlank() && !previous.equals(normalized.normalized, ignoreCase = true)
                val oldToken = if (changedServer) store.loadToken(previous) else null
                val deviceName = store.clientDeviceName()
                val deviceId = store.getOrCreateDeviceId()

                store.serverUrl = normalized.normalized
                store.targetDeviceName = deviceFilterInput.text?.toString().orEmpty()
                if (changedServer) {
                    authGeneration.incrementAndGet()
                    cancelQuickConnectPoll()
                    store.clearToken()
                    if (!oldToken.isNullOrBlank()) {
                        ioExecutor.execute {
                            client.logoutBestEffort(previous, oldToken, deviceName, deviceId)
                        }
                    }
                }
                serverStatusText.setTextColor(Color.parseColor("#A7D19B"))
                refreshUi()
                true
            }
        }
    }

    private fun startQuickConnect() {
        if (!saveServerSettings()) return
        val serverUrl = store.serverUrl
        val gen = authGeneration.incrementAndGet()
        cancelQuickConnectPoll()

        signInButton.isEnabled = false
        authStatusText.text = "Contacting Jellyfin Quick Connect..."
        authStatusText.setTextColor(Color.parseColor("#B7AEA4"))
        quickConnectCodeText.visibility = View.GONE

        val deviceName = store.clientDeviceName()
        val deviceId = store.getOrCreateDeviceId()

        ioExecutor.execute {
            try {
                val enabled = client.checkQuickConnectEnabled(serverUrl, deviceName, deviceId)
                if (authGeneration.get() != gen) return@execute
                if (!enabled) {
                    runOnUiThread {
                        if (authGeneration.get() != gen) return@runOnUiThread
                        signInButton.isEnabled = true
                        authStatusText.text = "Quick Connect is turned off on this server. Enable it in Jellyfin Dashboard -> General."
                        authStatusText.setTextColor(Color.parseColor("#E07B67"))
                    }
                    return@execute
                }
                val initiated = client.initiateQuickConnect(serverUrl, deviceName, deviceId)
                if (authGeneration.get() != gen) return@execute
                val formattedCode = if (initiated.code.length == 6) {
                    initiated.code.substring(0, 3) + " " + initiated.code.substring(3)
                } else {
                    initiated.code
                }
                pollDeadlineMs = System.currentTimeMillis() + TimeUnit.MINUTES.toMillis(5)
                runOnUiThread {
                    if (authGeneration.get() != gen) return@runOnUiThread
                    signInButton.isEnabled = true
                    quickConnectCodeText.text = formattedCode
                    quickConnectCodeText.visibility = View.VISIBLE
                    authStatusText.text = "Enter this code in Jellyfin on your phone or browser (Settings -> Quick Connect):"
                    authStatusText.setTextColor(Color.parseColor("#F3EFEA"))
                }
                scheduleQuickConnectPoll(gen, serverUrl, initiated.secret, deviceName, deviceId)
            } catch (ex: Exception) {
                runOnUiThread {
                    if (authGeneration.get() != gen) return@runOnUiThread
                    signInButton.isEnabled = true
                    authStatusText.text = ex.message ?: "Could not reach Jellyfin Quick Connect"
                    authStatusText.setTextColor(Color.parseColor("#E07B67"))
                }
            }
        }
    }

    private fun scheduleQuickConnectPoll(
        gen: Long,
        serverUrl: String,
        secret: String,
        deviceName: String,
        deviceId: String,
    ) {
        cancelQuickConnectPoll()
        if (authGeneration.get() != gen) return
        pollFuture = ioExecutor.scheduleWithFixedDelay({
            if (authGeneration.get() != gen) {
                cancelQuickConnectPoll()
                return@scheduleWithFixedDelay
            }
            if (System.currentTimeMillis() > pollDeadlineMs) {
                cancelQuickConnectPoll()
                runOnUiThread {
                    if (authGeneration.get() != gen) return@runOnUiThread
                    quickConnectCodeText.visibility = View.GONE
                    authStatusText.text = "Quick Connect code expired. Press Sign In to get a new code."
                    authStatusText.setTextColor(Color.parseColor("#E07B67"))
                }
                return@scheduleWithFixedDelay
            }
            try {
                val approved = client.pollQuickConnect(serverUrl, secret, deviceName, deviceId)
                if (authGeneration.get() != gen) {
                    cancelQuickConnectPoll()
                    return@scheduleWithFixedDelay
                }
                if (approved) {
                    val auth = client.authenticateWithQuickConnect(serverUrl, secret, deviceName, deviceId)
                    if (authGeneration.get() != gen || !store.serverUrl.equals(serverUrl, ignoreCase = true)) {
                        // Server changed or user signed out while auth was in flight: revoke immediately.
                        client.logoutBestEffort(serverUrl, auth.accessToken, deviceName, deviceId)
                        cancelQuickConnectPoll()
                        return@scheduleWithFixedDelay
                    }
                    store.saveToken(serverUrl, auth.accessToken)
                    store.userName = auth.userName
                    cancelQuickConnectPoll()
                    runOnUiThread {
                        quickConnectCodeText.visibility = View.GONE
                        refreshUi()
                    }
                }
            } catch (_: Exception) {
                // Keep polling until deadline on brief network hiccups.
            }
        }, 2_500L, 2_500L, TimeUnit.MILLISECONDS)
    }

    private fun cancelQuickConnectPoll() {
        pollFuture?.cancel(false)
        pollFuture = null
    }

    private fun signOut() {
        authGeneration.incrementAndGet()
        cancelQuickConnectPoll()
        val serverUrl = store.serverUrl
        val token = store.loadToken(serverUrl)
        val deviceName = store.clientDeviceName()
        val deviceId = store.getOrCreateDeviceId()
        store.clearToken()
        refreshUi()
        if (serverUrl.isNotBlank() && !token.isNullOrBlank()) {
            ioExecutor.execute {
                client.logoutBestEffort(serverUrl, token, deviceName, deviceId)
            }
        }
    }

    private fun toggleBindCapture() {
        if (BindingCaptureState.isCapturing.get()) {
            BindingCaptureState.isCapturing.set(false)
            refreshUi()
            return
        }
        BindingCaptureState.isCapturing.set(true)
        bindKeyButton.text = "Waiting for remote button... (Back to cancel)"
        keyStatusText.text = "Press the spare button on your TV remote now (such as Bookmark, Guide, Info, Star, or a color key)."
    }

    private fun openAccessibilitySettings() {
        try {
            startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
        } catch (_: Exception) {
            serviceStatusText.text = "Open Android TV Settings -> Device Preferences -> Accessibility -> Cleanyfin Quick-Mark Button."
        }
    }

    private fun runTestQuickMark() {
        val serverUrl = store.serverUrl
        if (serverUrl.isBlank() || !store.hasStoredTokenFor(serverUrl)) {
            testResultText.text = "Sign in first before testing."
            return
        }
        testMarkButton.isEnabled = false
        testResultText.text = "Sending test mark to $serverUrl..."
        testResultText.setTextColor(Color.parseColor("#B7AEA4"))

        val targetDevice = store.targetDeviceName.ifBlank { null }
        val deviceName = store.clientDeviceName()
        val deviceId = store.getOrCreateDeviceId()

        ioExecutor.execute {
            val token = store.loadToken(serverUrl)
            if (token.isNullOrBlank()) {
                runOnUiThread {
                    testMarkButton.isEnabled = true
                    refreshUi()
                    testResultText.text = "Sign in again with Quick Connect."
                    testResultText.setTextColor(Color.parseColor("#E07B67"))
                }
                return@execute
            }
            val outcome = client.quickCapture(serverUrl, token, "both", targetDevice, deviceName, deviceId)
            runOnUiThread {
                testMarkButton.isEnabled = true
                when (outcome) {
                    is JellyfinClient.QuickCaptureOutcome.Marked,
                    is JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
                    -> {
                        testResultText.text = "Success: moment marked on Jellyfin."
                        testResultText.setTextColor(Color.parseColor("#A7D19B"))
                    }

                    is JellyfinClient.QuickCaptureOutcome.HandoffArmed -> {
                        testResultText.text = "Success: marked and armed 3-minute Edit on phone banner."
                        testResultText.setTextColor(Color.parseColor("#A7D19B"))
                    }

                    is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                        store.clearToken()
                        refreshUi()
                        testResultText.text = "Session expired. Please sign in again with Quick Connect."
                        testResultText.setTextColor(Color.parseColor("#E07B67"))
                    }

                    is JellyfinClient.QuickCaptureOutcome.Refused -> {
                        testResultText.text = "Server connected, refused: ${outcome.message}"
                        testResultText.setTextColor(Color.parseColor("#E3B76B"))
                    }

                    is JellyfinClient.QuickCaptureOutcome.TransientError -> {
                        testResultText.text = "Network error: ${outcome.message}"
                        testResultText.setTextColor(Color.parseColor("#E07B67"))
                    }
                }
            }
        }
    }
}
