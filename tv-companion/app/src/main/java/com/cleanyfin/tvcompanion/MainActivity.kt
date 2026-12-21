package com.cleanyfin.tvcompanion

import android.accessibilityservice.AccessibilityServiceInfo
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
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
import android.widget.FrameLayout
import android.widget.ImageView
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

    private lateinit var progressText: TextView
    private lateinit var readyBanner: LinearLayout
    private lateinit var readySummaryText: TextView
    private lateinit var launchPlayerRow: LinearLayout
    private val stepBadges = mutableListOf<TextView>()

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
    private lateinit var modeModalButton: Button
    private lateinit var modeInstantButton: Button
    private lateinit var modeHintText: TextView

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
        stopButtonCapture()
        super.onPause()
    }

    override fun onDestroy() {
        stopButtonCapture()
        cancelQuickConnectPoll()
        ioExecutor.shutdownNow()
        super.onDestroy()
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (BindingCaptureState.isCapturing.get()) {
            if (event.action == KeyEvent.ACTION_DOWN) {
                handleCapturedButton(event.keyCode, event.scanCode)
            }
            return true
        }
        return super.dispatchKeyEvent(event)
    }

    private fun handleCapturedButton(keyCode: Int, scanCode: Int) {
        if (!BindingCaptureState.isCapturing.get()) return
        if (keyCode == KeyEvent.KEYCODE_BACK) {
            stopButtonCapture()
            keyStatusText.text = "Cancelled. Current button: ${currentBoundKeyLabel()}"
            return
        }
        if (!KeyBindingPolicy.isBindable(keyCode, scanCode)) {
            val label = KeyBindingPolicy.labelFor(keyCode, if (keyCode > 0) KeyEvent.keyCodeToString(keyCode) else null, scanCode)
            keyStatusText.text = "$label is reserved for TV navigation or volume. Press an unused remote button (or Back to cancel)."
            return
        }
        store.setTriggerButton(keyCode, scanCode)
        stopButtonCapture()
        refreshUi()
    }

    private fun stopButtonCapture() {
        BindingCaptureState.isCapturing.set(false)
        BindingCaptureState.onCapturedKey = null
        if (::bindKeyButton.isInitialized) {
            bindKeyButton.text = "Pick Button"
        }
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun buildUi(): View {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#0E0D0C"))
            isFillViewport = true
        }
        // Center a comfortable cinema column on widescreen 1080p/4K TVs so cards never stretch wall-to-wall.
        val outer = FrameLayout(this).apply {
            setPadding(dp(36), dp(28), dp(36), dp(40))
        }
        scroll.addView(outer)

        val maxColWidthPx = minOf(
            dp(720),
            (resources.displayMetrics.widthPixels - dp(72)).coerceAtLeast(dp(320)),
        )
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            layoutParams = FrameLayout.LayoutParams(
                maxColWidthPx,
                FrameLayout.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER_HORIZONTAL,
            )
        }
        outer.addView(root)

        // Brand header lockup with official Cleanyfin icon
        val brandRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        val appIcon = ImageView(this).apply {
            setImageResource(R.drawable.ic_launcher)
            layoutParams = LinearLayout.LayoutParams(dp(48), dp(48)).apply {
                rightMargin = dp(14)
            }
        }
        brandRow.addView(appIcon)
        val brandTextCol = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        val titleRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        titleRow.addView(
            TextView(this).apply {
                text = "Cleanyfin"
                setTextColor(Color.parseColor("#F5F2ED"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 26f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        titleRow.addView(
            TextView(this).apply {
                text = "TV"
                setTextColor(Color.parseColor("#141210"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                setTypeface(typeface, Typeface.BOLD)
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = dp(6).toFloat()
                    setColor(Color.parseColor("#D9B26A"))
                }
                setPadding(dp(8), dp(2), dp(8), dp(2))
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                ).apply {
                    leftMargin = dp(10)
                }
            },
        )
        brandTextCol.addView(titleRow)
        brandTextCol.addView(
            TextView(this).apply {
                text = "Quick-mark overlay and phone QR for Jellyfin TV and Wholphin"
                setTextColor(Color.parseColor("#A59C91"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
                setPadding(0, dp(2), 0, 0)
            },
        )
        brandRow.addView(brandTextCol)
        root.addView(brandRow)

        progressText = TextView(this).apply {
            setTextColor(Color.parseColor("#D9B26A"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
            setTypeface(typeface, Typeface.BOLD)
            setPadding(0, dp(2), 0, dp(14))
        }
        root.addView(progressText)

        readyBanner = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundResource(R.drawable.ready_card_bg)
            setPadding(dp(20), dp(16), dp(20), dp(16))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(16)
            }
            visibility = View.GONE
        }
        readyBanner.addView(TextView(this).apply {
            text = "\u2713 All Set — You're Ready to Watch"
            setTextColor(Color.parseColor("#A7D19B"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 19f)
            setTypeface(typeface, Typeface.BOLD)
            setPadding(0, 0, 0, dp(8))
        })
        readySummaryText = TextView(this).apply {
            setTextColor(Color.parseColor("#F3EFEA"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(0, 0, 0, dp(12))
        }
        readyBanner.addView(readySummaryText)
        launchPlayerRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        readyBanner.addView(launchPlayerRow)
        root.addView(readyBanner)

        // Step 1: Server & optional TV device filter
        val serverCard = makeCard(1, "Connect to Jellyfin")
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

        serverCard.addView(makeHint("Optional: this TV's name (only needed if two TVs play on your account at the same time):"))
        deviceFilterInput = makeInput("e.g. Living Room TV (optional)", InputType.TYPE_CLASS_TEXT).apply {
            setText(store.targetDeviceName)
        }
        serverCard.addView(deviceFilterInput)

        val saveServerBtn = makeButton("Save Server") { saveServerSettings() }
        serverCard.addView(saveServerBtn)
        serverStatusText = makeStatusText()
        serverCard.addView(serverStatusText)
        root.addView(serverCard)

        // Step 2: Quick Connect
        val authCard = makeCard(2, "Sign In")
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
        signInButton = makeButton("Get Sign-In Code") { startQuickConnect() }
        signOutButton = makeButton("Sign Out") { signOut() }
        authRow.addView(signInButton)
        authRow.addView(spaceX(12))
        authRow.addView(signOutButton)
        authCard.addView(authRow)
        root.addView(authCard)

        // Step 3: Turn on Accessibility permission FIRST so system shortcut buttons like Star can be captured!
        val svcCard = makeCard(3, "Allow Remote Button Access")
        svcCard.addView(makeHint("Android TV needs permission so Cleanyfin can hear your remote button while you watch movies in Jellyfin TV or Wholphin. It never reads your screen."))
        serviceStatusText = makeStatusText()
        svcCard.addView(serviceStatusText)

        val svcRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        openAccessibilityButton = makeButton("Open TV Settings") { openAccessibilitySettings() }
        svcRow.addView(openAccessibilityButton)
        svcCard.addView(svcRow)
        root.addView(svcCard)

        // Step 4: Choose remote button to mark scenes + test
        val keyCard = makeCard(4, "Pick Your \"Mark Scene\" Button")
        keyCard.addView(makeHint("Good picks: the Star button, Free TV / Guide, or an unused app button (like Paramount+ or Netflix)."))
        keyStatusText = makeStatusText()
        keyCard.addView(keyStatusText)

        val keyRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        bindKeyButton = makeButton("Pick Button") { toggleBindCapture() }
        clearKeyButton = makeButton("Clear") {
            stopButtonCapture()
            store.clearTriggerButton()
            refreshUi()
        }
        testMarkButton = makeButton("Send Test Mark") { runTestQuickMark() }
        keyRow.addView(bindKeyButton)
        keyRow.addView(spaceX(12))
        keyRow.addView(clearKeyButton)
        keyRow.addView(spaceX(12))
        keyRow.addView(testMarkButton)
        keyCard.addView(keyRow)

        keyCard.addView(makeHint("What happens when you press this button:").apply {
            setPadding(0, dp(12), 0, dp(6))
        })
        val modeRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        modeModalButton = makeButton("Open Quick Menu") {
            store.triggerMode = SecureTokenStore.MODE_MODAL
            refreshUi()
        }
        modeInstantButton = makeButton("Silent Instant Mark") {
            store.triggerMode = SecureTokenStore.MODE_INSTANT
            refreshUi()
        }
        modeRow.addView(modeModalButton)
        modeRow.addView(spaceX(12))
        modeRow.addView(modeInstantButton)
        keyCard.addView(modeRow)
        modeHintText = makeHint("")
        keyCard.addView(modeHintText)

        testResultText = makeStatusText()
        keyCard.addView(testResultText)
        root.addView(keyCard)

        return scroll
    }

    private fun makeCard(stepNumber: Int, title: String): LinearLayout {
        val card = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundResource(R.drawable.card_bg)
            setPadding(dp(22), dp(18), dp(22), dp(18))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(14)
            }
        }
        val titleRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        val badge = TextView(this).apply {
            text = stepNumber.toString()
            gravity = Gravity.CENTER
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
            setTypeface(typeface, Typeface.BOLD)
            layoutParams = LinearLayout.LayoutParams(dp(26), dp(26)).apply {
                rightMargin = dp(10)
            }
        }
        stepBadges.add(badge)
        titleRow.addView(badge)
        titleRow.addView(
            TextView(this).apply {
                text = title
                setTextColor(Color.parseColor("#F5F2ED"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 17f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        card.addView(titleRow)
        return card
    }

    private fun updateStepBadges(stepDone: List<Boolean>) {
        val firstPending = stepDone.indexOfFirst { !it }
        for (i in stepBadges.indices) {
            val badge = stepBadges[i]
            val done = stepDone.getOrElse(i) { false }
            val isNext = i == firstPending
            badge.text = if (done) "\u2713" else (i + 1).toString()
            badge.setTextColor(
                Color.parseColor(
                    when {
                        done -> "#102116"
                        isNext -> "#141210"
                        else -> "#A59C91"
                    },
                ),
            )
            badge.background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(
                    Color.parseColor(
                        when {
                            done -> "#79C189"
                            isNext -> "#D9B26A"
                            else -> "#292521"
                        },
                    ),
                )
            }
        }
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
        val scan = store.triggerScanCode
        return KeyBindingPolicy.labelFor(code, if (code > 0) KeyEvent.keyCodeToString(code) else null, scan)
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
            authStatusText.text = "Signed in as $who."
            authStatusText.setTextColor(Color.parseColor("#A7D19B"))
            signOutButton.isEnabled = true
            quickConnectCodeText.visibility = View.GONE
        } else {
            authStatusText.text = if (pollFuture != null) {
                "Enter the code below in Jellyfin on your phone or computer (Settings -> Quick Connect)."
            } else {
                "Not signed in yet."
            }
            authStatusText.setTextColor(Color.parseColor("#B7AEA4"))
            signOutButton.isEnabled = false
        }

        if (!BindingCaptureState.isCapturing.get()) {
            keyStatusText.text = "Chosen button: ${currentBoundKeyLabel()}"
            bindKeyButton.text = "Pick Button"
        }
        clearKeyButton.isEnabled = store.hasTriggerButton()

        val isModalMode = store.triggerMode != SecureTokenStore.MODE_INSTANT
        modeModalButton.setBackgroundResource(if (isModalMode) R.drawable.btn_active_bg else R.drawable.btn_bg)
        modeModalButton.setTextColor(Color.parseColor(if (isModalMode) "#1A1408" else "#F3EFEA"))
        modeInstantButton.setBackgroundResource(if (!isModalMode) R.drawable.btn_active_bg else R.drawable.btn_bg)
        modeInstantButton.setTextColor(Color.parseColor(if (!isModalMode) "#1A1408" else "#F3EFEA"))
        modeHintText.text = if (isModalMode) {
            "Tap = open Quick Menu (Mark, Start/Stop scene, Quick tag, Phone QR). Hold (0.7s) = open Phone QR directly."
        } else {
            "Tap = save a silent timestamp mark without showing a menu. Hold (0.7s) = open Quick Menu."
        }

        val svcActive = isAccessibilityServiceEnabled()
        if (svcActive) {
            serviceStatusText.text = "Status: On and ready. You can pick any button (including Star) below."
            serviceStatusText.setTextColor(Color.parseColor("#A7D19B"))
        } else {
            serviceStatusText.text = "Status: Off. Open TV Settings -> Accessibility and turn on Cleanyfin Quick-Mark Button first."
            serviceStatusText.setTextColor(Color.parseColor("#E3B76B"))
        }

        testMarkButton.isEnabled = signedIn && url.isNotBlank()

        val hasServer = url.isNotBlank()
        val hasButton = store.hasTriggerButton()
        val stepDone = listOf(hasServer, signedIn, svcActive, hasButton)
        updateStepBadges(stepDone)
        val doneCount = stepDone.count { it }
        if (doneCount == 4) {
            progressText.visibility = View.GONE
            readySummaryText.text = buildString {
                append("Button ready: ${currentBoundKeyLabel()}.\n")
                if (isModalMode) {
                    append("Tap while watching = opens the Quick Menu over your movie (Mark moment, Start/Stop scene, Quick tag, or Phone QR).\n")
                    append("Hold (0.7s) = marks and opens the Phone QR right away for 3-minute handoff.\n")
                } else {
                    append("Tap while watching = saves a silent rough timestamp bookmark (nothing skips until you review and publish).\n")
                    append("Hold (0.7s) = opens the Quick Menu over your movie.\n")
                }
                append("Refine exact start/stop and publish at $url/cleanyfin/review.\n")
                append("In Jellyfin TV or Wholphin: turn on Commercial segment auto-skip. You don't need to open Cleanyfin TV again.")
            }
            populateLaunchButtons()
            readyBanner.visibility = View.VISIBLE
        } else {
            readyBanner.visibility = View.GONE
            val nextStep = when {
                !hasServer -> "1. Connect to Jellyfin"
                !signedIn -> "2. Sign In"
                !svcActive -> "3. Allow Remote Button Access"
                else -> "4. Pick Your \"Mark Scene\" Button"
            }
            progressText.text = "Setup progress: $doneCount of 4 done — next: $nextStep"
            progressText.visibility = View.VISIBLE
        }
    }

    private fun populateLaunchButtons() {
        launchPlayerRow.removeAllViews()
        val candidates = listOf(
            "com.github.damontecres.wholphin" to "Open Wholphin",
            "com.github.damontecres.wholphin.debug" to "Open Wholphin",
            "org.jellyfin.androidtv" to "Open Jellyfin",
            "org.jellyfin.androidtv.debug" to "Open Jellyfin",
        )
        val addedLabels = mutableSetOf<String>()
        var addedAny = false
        for ((pkg, label) in candidates) {
            if (label in addedLabels) continue
            val intent = packageManager.getLeanbackLaunchIntentForPackage(pkg)
                ?: packageManager.getLaunchIntentForPackage(pkg)
                ?: continue
            addedLabels.add(label)
            if (addedAny) launchPlayerRow.addView(spaceX(12))
            val btn = makeButton(label) {
                try {
                    startActivity(intent)
                } catch (_: Exception) {
                    goHome()
                }
            }
            if (!addedAny) {
                btn.setBackgroundResource(R.drawable.btn_active_bg)
                btn.setTextColor(Color.parseColor("#1A1408"))
            }
            launchPlayerRow.addView(btn)
            addedAny = true
        }
        if (addedAny) launchPlayerRow.addView(spaceX(12))
        val homeBtn = makeButton("Back to TV Home") { goHome() }
        if (!addedAny) {
            homeBtn.setBackgroundResource(R.drawable.btn_active_bg)
            homeBtn.setTextColor(Color.parseColor("#1A1408"))
        }
        launchPlayerRow.addView(homeBtn)
    }

    private fun goHome() {
        val home = Intent(Intent.ACTION_MAIN).apply {
            addCategory(Intent.CATEGORY_HOME)
            flags = Intent.FLAG_ACTIVITY_NEW_TASK
        }
        try {
            startActivity(home)
        } catch (_: Exception) {
            finish()
        }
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
            stopButtonCapture()
            refreshUi()
            return
        }
        BindingCaptureState.onCapturedKey = { code, scan -> handleCapturedButton(code, scan) }
        BindingCaptureState.isCapturing.set(true)
        bindKeyButton.text = "Press a remote button... (Back to cancel)"
        keyStatusText.text = if (isAccessibilityServiceEnabled()) {
            "Waiting for your button press (Star, Guide, Info, or any unused key)..."
        } else {
            "Waiting for your button press... Tip: turn on Step 3 first if you want to use the Star button."
        }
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
                        testResultText.text = "Success! Marked the scene — open Cleanyfin on your phone to edit it."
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
