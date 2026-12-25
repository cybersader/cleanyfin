package com.cleanyfin.tvcompanion

import android.accessibilityservice.AccessibilityServiceInfo
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.media.AudioManager
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.accessibility.AccessibilityManager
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
 * Quiet, 10-foot Google TV setup screen for Cleanyfin Quick-Mark.
 *
 * Design principles:
 * - Flat obsidian canvas with hairline dividers (no nested bordered boxes).
 * - Unmistakable D-pad focus: focused button turns crisp pure white (#FFFFFF) with dark text
 *   and gentle 1.04x lift; selected toggles use a calm warm tint so focus never competes.
 * - Concise labels, zero walls of text, white Jellyfin/Wholphin player marks, and a live
 *   grayed-out `http://` / `https://` prefix directly inside the server address input.
 */
class MainActivity : Activity() {
    private data class TvButton(
        val root: LinearLayout,
        val iconView: ImageView?,
        val labelView: TextView,
        var selected: Boolean = false,
    )

    private lateinit var store: SecureTokenStore
    private val client = JellyfinClient()
    private val ioExecutor: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()

    private lateinit var headerSummaryText: TextView
    private lateinit var readySection: LinearLayout
    private lateinit var readyMetaText: TextView
    private lateinit var launchPlayerRow: LinearLayout
    private val stepDots = mutableListOf<View>()
    private val stepValues = mutableListOf<TextView>()

    private lateinit var httpButton: TvButton
    private lateinit var httpsButton: TvButton
    private lateinit var schemePrefixText: TextView
    private lateinit var serverUrlInput: EditText
    private lateinit var deviceFilterInput: EditText
    private lateinit var saveServerButton: TvButton
    private lateinit var serverErrorText: TextView
    private var useHttps: Boolean = false

    private lateinit var quickConnectCodeText: TextView
    private lateinit var authNoteText: TextView
    private lateinit var signInButton: TvButton
    private lateinit var signOutButton: TvButton

    private lateinit var openAccessibilityButton: TvButton

    private lateinit var bindKeyButton: TvButton
    private lateinit var clearKeyButton: TvButton
    private lateinit var testMarkButton: TvButton
    private lateinit var modeModalButton: TvButton
    private lateinit var modeInstantButton: TvButton
    private lateinit var modeCaptionText: TextView
    private lateinit var keyNoteText: TextView

    private lateinit var liveMuteStatusValue: TextView
    private lateinit var liveMuteOffButton: TvButton
    private lateinit var liveMuteOnButton: TvButton
    private lateinit var testMuteButton: TvButton
    private lateinit var pad0Button: TvButton
    private lateinit var pad250Button: TvButton
    private lateinit var pad500Button: TvButton
    private lateinit var liveMuteCaptionText: TextView
    private lateinit var liveMuteNoteText: TextView

    private val mainHandler = Handler(Looper.getMainLooper())
    private var testMuteRestoreRunnable: Runnable? = null
    @Volatile
    private var testMuteActive: Boolean = false
    private var testMuteRestoreUnmute: Boolean = false

    private var initialFocusApplied: Boolean = false

    @Volatile
    private var pollFuture: ScheduledFuture<*>? = null
    private var pollDeadlineMs: Long = 0L
    private val authGeneration = AtomicLong(0L)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = SecureTokenStore(this)
        recoverOrphanedMuteIfServiceStopped()
        setContentView(buildUi())
        refreshUi()
    }

    private fun recoverOrphanedMuteIfServiceStopped() {
        if (!store.cleanyfinOwnsMute || BindingCaptureState.isServiceConnected.get()) return
        try {
            val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
            if (am.isStreamMute(AudioManager.STREAM_MUSIC)) {
                am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
            }
            if (!am.isStreamMute(AudioManager.STREAM_MUSIC)) {
                store.cleanyfinOwnsMute = false
            }
        } catch (_: Exception) {
            // Best-effort recovery.
        }
    }

    override fun onResume() {
        super.onResume()
        refreshUi()
        if (!initialFocusApplied) {
            initialFocusApplied = true
            focusPrimaryAction()
        }
    }

    override fun onPause() {
        stopButtonCapture()
        super.onPause()
    }

    override fun onDestroy() {
        stopButtonCapture()
        cancelQuickConnectPoll()
        restoreTestMuteIfNeeded()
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
            setNote(keyNoteText, "Cancelled.", isError = false)
            return
        }
        if (!KeyBindingPolicy.isBindable(keyCode, scanCode)) {
            val label = KeyBindingPolicy.labelFor(keyCode, if (keyCode > 0) KeyEvent.keyCodeToString(keyCode) else null, scanCode)
            setNote(keyNoteText, "$label is reserved. Try another button.", isError = true)
            return
        }
        store.setTriggerButton(keyCode, scanCode)
        stopButtonCapture()
        setNote(keyNoteText, "", isError = false)
        refreshUi()
    }

    private fun stopButtonCapture() {
        BindingCaptureState.isCapturing.set(false)
        BindingCaptureState.onCapturedKey = null
        if (::bindKeyButton.isInitialized) {
            bindKeyButton.labelView.text = "Pick Button"
        }
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun buildUi(): View {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#0E0E10"))
            isFillViewport = true
            descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
        }
        val outer = FrameLayout(this).apply {
            setPadding(dp(44), dp(32), dp(44), dp(44))
        }
        scroll.addView(outer)

        val maxColWidthPx = minOf(
            dp(700),
            (resources.displayMetrics.widthPixels - dp(88)).coerceAtLeast(dp(320)),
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

        // Quiet brand header: Cleanyfin mark + "Cleanyfin Quick-Mark"
        val brandRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(20)
            }
        }
        brandRow.addView(
            ImageView(this).apply {
                setImageResource(R.drawable.ic_cleanyfin_mark)
                layoutParams = LinearLayout.LayoutParams(dp(34), dp(34)).apply {
                    rightMargin = dp(12)
                }
            },
        )
        val brandTextCol = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        brandTextCol.addView(
            TextView(this).apply {
                text = "Cleanyfin Quick-Mark"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 22f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        headerSummaryText = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
            setPadding(0, dp(2), 0, 0)
        }
        brandTextCol.addView(headerSummaryText)
        brandRow.addView(brandTextCol)
        root.addView(brandRow)

        // Borderless Ready launch strip (only visible when all 4 steps are done)
        readySection = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            visibility = View.GONE
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(18)
            }
        }
        val readyHeader = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(12)
            }
        }
        readyHeader.addView(
            View(this).apply {
                layoutParams = LinearLayout.LayoutParams(dp(9), dp(9)).apply {
                    rightMargin = dp(8)
                }
                background = GradientDrawable().apply {
                    shape = GradientDrawable.OVAL
                    setColor(Color.parseColor("#68B87E"))
                }
            },
        )
        readyHeader.addView(
            TextView(this).apply {
                text = "Ready"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        readyMetaText = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(dp(12), 0, 0, 0)
        }
        readyHeader.addView(readyMetaText)
        readySection.addView(readyHeader)

        launchPlayerRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        readySection.addView(launchPlayerRow)
        root.addView(readySection)

        // ---- 1. Server ----
        root.addView(makeDivider())
        val serverSec = makeSection("Server")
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
        httpButton = makeTvButton("HTTP") { setScheme(false) }
        httpsButton = makeTvButton("HTTPS") { setScheme(true) }
        schemeRow.addView(httpButton.root)
        schemeRow.addView(spaceX(8))
        schemeRow.addView(httpsButton.root)
        serverSec.addView(schemeRow)

        // Unified URL bar with grayed-out live "http://" or "https://" prefix
        val urlBar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundResource(R.drawable.input_bar_bg)
            setPadding(dp(14), dp(4), dp(14), dp(4))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        schemePrefixText = TextView(this).apply {
            setTextColor(Color.parseColor("#686872"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            typeface = Typeface.MONOSPACE
            setPadding(0, dp(8), dp(2), dp(8))
        }
        urlBar.addView(schemePrefixText)
        serverUrlInput = EditText(this).apply {
            hint = "jellyfin.local:8096"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            isSingleLine = true
            background = null
            setTextColor(Color.parseColor("#F5F5F7"))
            setHintTextColor(Color.parseColor("#54545C"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            setPadding(0, dp(8), 0, dp(8))
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            setText(savedHost)
            setOnFocusChangeListener { _, hasFocus ->
                urlBar.background = makeInputBarDrawable(hasFocus)
            }
        }
        urlBar.addView(serverUrlInput)
        serverSec.addView(urlBar)
        updateSchemeUi()

        val filterBar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundResource(R.drawable.input_bar_bg)
            setPadding(dp(14), dp(4), dp(14), dp(4))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(12)
            }
        }
        deviceFilterInput = EditText(this).apply {
            hint = "Device filter: this TV's Jellyfin name (required for live muting)"
            inputType = InputType.TYPE_CLASS_TEXT
            isSingleLine = true
            background = null
            setTextColor(Color.parseColor("#F5F5F7"))
            setHintTextColor(Color.parseColor("#54545C"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(0, dp(8), 0, dp(8))
            layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
            setText(store.targetDeviceName)
            setOnFocusChangeListener { _, hasFocus ->
                filterBar.background = makeInputBarDrawable(hasFocus)
            }
        }
        filterBar.addView(deviceFilterInput)
        serverSec.addView(filterBar)

        val serverBtnRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        saveServerButton = makeTvButton("Save Server") { saveServerSettings() }
        serverBtnRow.addView(saveServerButton.root)
        serverSec.addView(serverBtnRow)

        serverErrorText = makeNoteText()
        serverSec.addView(serverErrorText)
        root.addView(serverSec)

        // ---- 2. Account ----
        root.addView(makeDivider())
        val authSec = makeSection("Account")
        quickConnectCodeText = TextView(this).apply {
            setTextColor(Color.parseColor("#D9B26A"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 34f)
            setTypeface(Typeface.MONOSPACE, Typeface.BOLD)
            setPadding(0, dp(2), 0, dp(8))
            visibility = View.GONE
        }
        authSec.addView(quickConnectCodeText)

        val authRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        signInButton = makeTvButton("Sign In with Quick Connect", iconRes = R.drawable.ic_jellyfin_white) {
            startQuickConnect()
        }
        signOutButton = makeTvButton("Sign Out") { signOut() }
        authRow.addView(signInButton.root)
        authRow.addView(spaceX(10))
        authRow.addView(signOutButton.root)
        authSec.addView(authRow)

        authNoteText = makeNoteText()
        authSec.addView(authNoteText)
        root.addView(authSec)

        // ---- 3. Remote Access ----
        root.addView(makeDivider())
        val svcSec = makeSection("Remote Access")
        val svcRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        openAccessibilityButton = makeTvButton("Open Accessibility Settings") { openAccessibilitySettings() }
        svcRow.addView(openAccessibilityButton.root)
        svcSec.addView(svcRow)
        root.addView(svcSec)

        // ---- 4. Remote Button & Mode ----
        root.addView(makeDivider())
        val keySec = makeSection("Remote Button")
        val keyRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        bindKeyButton = makeTvButton("Pick Button") { toggleBindCapture() }
        clearKeyButton = makeTvButton("Clear") {
            stopButtonCapture()
            store.clearTriggerButton()
            refreshUi()
        }
        testMarkButton = makeTvButton("Test Mark") { runTestQuickMark() }
        keyRow.addView(bindKeyButton.root)
        keyRow.addView(spaceX(10))
        keyRow.addView(clearKeyButton.root)
        keyRow.addView(spaceX(10))
        keyRow.addView(testMarkButton.root)
        keySec.addView(keyRow)

        val modeRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        modeModalButton = makeTvButton("Quick-Mark Menu") {
            store.triggerMode = SecureTokenStore.MODE_MODAL
            refreshUi()
        }
        modeInstantButton = makeTvButton("Silent Instant Mark") {
            store.triggerMode = SecureTokenStore.MODE_INSTANT
            refreshUi()
        }
        modeRow.addView(modeModalButton.root)
        modeRow.addView(spaceX(10))
        modeRow.addView(modeInstantButton.root)
        keySec.addView(modeRow)

        modeCaptionText = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
            setPadding(0, dp(8), 0, 0)
        }
        keySec.addView(modeCaptionText)

        keyNoteText = makeNoteText()
        keySec.addView(keyNoteText)
        root.addView(keySec)

        // Optional section: Live Profanity Muting (Experimental)
        root.addView(makeDivider())
        val muteSec = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(0, dp(16), 0, dp(18))
        }
        val muteHeader = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(12)
            }
        }
        muteHeader.addView(
            TextView(this).apply {
                text = "Live Profanity Muting (Experimental)"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        liveMuteStatusValue = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            gravity = Gravity.END
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        muteHeader.addView(liveMuteStatusValue)
        muteSec.addView(muteHeader)

        val muteToggleRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        liveMuteOffButton = makeTvButton("Off") {
            store.liveMuteEnabled = false
            LiveMuteBridge.notifyConfigChanged()
            setNote(liveMuteNoteText, "", isError = false)
            refreshUi()
        }
        liveMuteOnButton = makeTvButton("On") {
            store.liveMuteEnabled = true
            LiveMuteBridge.notifyConfigChanged()
            setNote(liveMuteNoteText, "Live muting enabled. Start a movie in Wholphin or Jellyfin TV to test.", isError = false)
            refreshUi()
        }
        testMuteButton = makeTvButton("Test TV Mute (2s)") { runTestTvMute() }
        muteToggleRow.addView(liveMuteOffButton.root)
        muteToggleRow.addView(spaceX(10))
        muteToggleRow.addView(liveMuteOnButton.root)
        muteToggleRow.addView(spaceX(10))
        muteToggleRow.addView(testMuteButton.root)
        muteSec.addView(muteToggleRow)

        val padRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        padRow.addView(
            TextView(this).apply {
                text = "Timing cushion"
                setTextColor(Color.parseColor("#8E8E96"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
                setPadding(0, 0, dp(12), 0)
            },
        )
        pad0Button = makeTvButton("0 ms") { setLiveMutePad(0L) }
        pad250Button = makeTvButton("250 ms") { setLiveMutePad(250L) }
        pad500Button = makeTvButton("500 ms") { setLiveMutePad(500L) }
        padRow.addView(pad0Button.root)
        padRow.addView(spaceX(10))
        padRow.addView(pad250Button.root)
        padRow.addView(spaceX(10))
        padRow.addView(pad500Button.root)
        muteSec.addView(padRow)

        liveMuteCaptionText = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
            setPadding(0, dp(8), 0, 0)
        }
        muteSec.addView(liveMuteCaptionText)

        liveMuteNoteText = makeNoteText()
        muteSec.addView(liveMuteNoteText)
        root.addView(muteSec)

        return scroll
    }

    private fun makeDivider(): View = View(this).apply {
        setBackgroundColor(Color.parseColor("#202025"))
        layoutParams = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT,
            dp(1),
        )
    }

    private fun makeInputBarDrawable(focused: Boolean): GradientDrawable = GradientDrawable().apply {
        shape = GradientDrawable.RECTANGLE
        cornerRadius = dp(10).toFloat()
        setColor(Color.parseColor(if (focused) "#1F1F24" else "#16161A"))
        if (focused) {
            setStroke(dp(2), Color.parseColor("#FFFFFF"))
        }
    }

    private fun makeSection(title: String): LinearLayout {
        val sec = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(0, dp(16), 0, dp(18))
        }
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(12)
            }
        }
        val dot = View(this).apply {
            layoutParams = LinearLayout.LayoutParams(dp(8), dp(8)).apply {
                rightMargin = dp(10)
            }
        }
        stepDots.add(dot)
        row.addView(dot)
        row.addView(
            TextView(this).apply {
                text = title
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        val valueTv = TextView(this).apply {
            setTextColor(Color.parseColor("#8E8E96"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            gravity = Gravity.END
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        stepValues.add(valueTv)
        row.addView(valueTv)
        sec.addView(row)
        return sec
    }

    private fun makeTvButton(
        label: String,
        iconRes: Int? = null,
        onClick: () -> Unit,
    ): TvButton {
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundResource(R.drawable.btn_tv)
            setPadding(dp(16), dp(11), dp(18), dp(11))
            isFocusable = true
            isFocusableInTouchMode = false
            isClickable = true
        }
        val iconView = iconRes?.let { res ->
            ImageView(this).apply {
                setImageResource(res)
                layoutParams = LinearLayout.LayoutParams(dp(18), dp(18)).apply {
                    rightMargin = dp(9)
                }
            }.also { container.addView(it) }
        }
        val labelView = TextView(this).apply {
            text = label
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14.5f)
            setTypeface(typeface, Typeface.BOLD)
        }
        container.addView(labelView)

        val btn = TvButton(container, iconView, labelView)
        applyTvButtonVisual(btn, focused = false)

        container.setOnFocusChangeListener { v, hasFocus ->
            applyTvButtonVisual(btn, focused = hasFocus)
            val scale = if (hasFocus) 1.04f else 1.0f
            v.animate().scaleX(scale).scaleY(scale).setDuration(90L).start()
            v.elevation = if (hasFocus) dp(6).toFloat() else 0f
        }
        container.setOnClickListener {
            if (container.isEnabled) onClick()
        }
        return btn
    }

    private fun setTvButtonEnabled(btn: TvButton, enabled: Boolean) {
        btn.root.isEnabled = enabled
        btn.root.isFocusable = enabled
        applyTvButtonVisual(btn, focused = btn.root.isFocused)
    }

    private fun setTvButtonSelected(btn: TvButton, selected: Boolean) {
        btn.selected = selected
        btn.root.setBackgroundResource(if (selected) R.drawable.btn_tv_selected else R.drawable.btn_tv)
        applyTvButtonVisual(btn, focused = btn.root.isFocused)
    }

    private fun applyTvButtonVisual(btn: TvButton, focused: Boolean) {
        val fg = when {
            !btn.root.isEnabled -> Color.parseColor("#54545C")
            focused -> Color.parseColor("#101012")
            btn.selected -> Color.parseColor("#E3B76B")
            else -> Color.parseColor("#E5E5EA")
        }
        btn.labelView.setTextColor(fg)
        btn.iconView?.setColorFilter(fg)
    }

    private fun makeNoteText(): TextView = TextView(this).apply {
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
        setPadding(0, dp(8), 0, 0)
        visibility = View.GONE
    }

    private fun setNote(tv: TextView, text: String, isError: Boolean) {
        if (text.isBlank()) {
            tv.visibility = View.GONE
            tv.text = ""
            return
        }
        tv.text = text
        tv.setTextColor(Color.parseColor(if (isError) "#F0A399" else "#9A9AA2"))
        tv.visibility = View.VISIBLE
    }

    private fun spaceX(dpWidth: Int): View = View(this).apply {
        layoutParams = LinearLayout.LayoutParams(dp(dpWidth), 1)
    }

    private fun currentBoundKeyLabel(): String {
        val code = store.triggerKeyCode
        val scan = store.triggerScanCode
        return KeyBindingPolicy.labelFor(code, if (code > 0) KeyEvent.keyCodeToString(code) else null, scan)
    }

    private fun updateStepDots(stepDone: List<Boolean>) {
        val firstPending = stepDone.indexOfFirst { !it }
        for (i in stepDots.indices) {
            val done = stepDone.getOrElse(i) { false }
            val isNext = i == firstPending
            stepDots[i].background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(
                    Color.parseColor(
                        when {
                            done -> "#68B87E"
                            isNext -> "#D9B26A"
                            else -> "#3A3A42"
                        },
                    ),
                )
            }
        }
    }

    private fun focusPrimaryAction() {
        val url = store.serverUrl
        val hasServer = url.isNotBlank()
        val signedIn = store.hasStoredTokenFor(url)
        val svcActive = isAccessibilityServiceEnabled()
        val hasButton = store.hasTriggerButton()

        val target: View = when {
            hasServer && signedIn && svcActive && hasButton && launchPlayerRow.childCount > 0 ->
                launchPlayerRow.getChildAt(0)
            !hasServer -> saveServerButton.root
            !signedIn -> signInButton.root
            !svcActive -> openAccessibilityButton.root
            else -> bindKeyButton.root
        }
        target.post { target.requestFocus() }
    }

    private fun refreshUi() {
        val url = store.serverUrl
        val hasServer = url.isNotBlank()
        val signedIn = store.hasStoredTokenFor(url)
        val svcActive = isAccessibilityServiceEnabled()
        val hasButton = store.hasTriggerButton()
        val isModalMode = store.triggerMode != SecureTokenStore.MODE_INSTANT

        stepValues[0].text = if (hasServer) url.removePrefix("http://").removePrefix("https://") else "Not set"
        stepValues[1].text = if (signedIn) store.userName.ifBlank { "Signed in" } else "Not signed in"
        stepValues[2].text = if (svcActive) "Enabled" else "Off"
        stepValues[3].text = if (hasButton) currentBoundKeyLabel() else "Not set"

        setTvButtonEnabled(signOutButton, signedIn)
        if (signedIn) {
            quickConnectCodeText.visibility = View.GONE
            if (pollFuture == null) setNote(authNoteText, "", isError = false)
        }

        if (!BindingCaptureState.isCapturing.get()) {
            bindKeyButton.labelView.text = "Pick Button"
        }
        setTvButtonEnabled(clearKeyButton, hasButton)
        setTvButtonEnabled(testMarkButton, signedIn && hasServer)

        setTvButtonSelected(modeModalButton, isModalMode)
        setTvButtonSelected(modeInstantButton, !isModalMode)
        modeCaptionText.text = if (isModalMode) {
            "Tap opens Quick-Mark Menu, hold opens Phone Remote QR."
        } else {
            "Tap marks silently, hold opens Quick-Mark Menu."
        }

        val stepDone = listOf(hasServer, signedIn, svcActive, hasButton)
        updateStepDots(stepDone)
        val doneCount = stepDone.count { it }

        if (doneCount == 4) {
            val who = store.userName.ifBlank { "Signed in" }
            headerSummaryText.text = "Press ${currentBoundKeyLabel()} while watching"
            readyMetaText.text = "${currentBoundKeyLabel()}, $who"
            populateLaunchButtons()
            readySection.visibility = View.VISIBLE
        } else {
            readySection.visibility = View.GONE
            headerSummaryText.text = "$doneCount of 4 steps ready"
        }

        val liveMuteOn = store.liveMuteEnabled
        val hasTargetDevice = store.targetDeviceName.isNotBlank()
        val padMs = store.liveMutePadMs
        setTvButtonSelected(liveMuteOffButton, !liveMuteOn)
        setTvButtonSelected(liveMuteOnButton, liveMuteOn)
        setTvButtonEnabled(liveMuteOnButton, signedIn && hasServer && svcActive && hasTargetDevice)
        setTvButtonSelected(pad0Button, padMs == 0L)
        setTvButtonSelected(pad250Button, padMs == 250L)
        setTvButtonSelected(pad500Button, padMs == 500L)
        val liveText = LiveMuteBridge.liveStatus.ifBlank { if (liveMuteOn) "On" else "Off" }
        liveMuteStatusValue.text = if (liveMuteOn) "$liveText (${padMs} ms)" else "Off"
        liveMuteCaptionText.text = when {
            !svcActive -> "Enable the Accessibility service above and sign in to use live TV muting."
            !hasTargetDevice -> "Enter this TV's Jellyfin Device filter in Step 1 (for example Living Room TV) and click Save before turning on live muting, so playback on another device never mutes this TV."
            else -> "Mutes Android TV media audio over marked mute spans for the signed-in account's /cleanyfin/profiles rules across Wholphin and Jellyfin TV. Raw HDMI Dolby/DTS passthrough cannot be muted by Android; switch TV audio output to PCM if sound does not mute."
        }
    }

    private fun populateLaunchButtons() {
        val previouslyFocusedLabel = (currentFocus as? LinearLayout)?.let { focused ->
            (0 until focused.childCount)
                .mapNotNull { focused.getChildAt(it) as? TextView }
                .firstOrNull()?.text?.toString()
        }
        launchPlayerRow.removeAllViews()
        val candidates = listOf(
            Triple("com.github.damontecres.wholphin", "Wholphin", R.drawable.ic_wholphin_white),
            Triple("com.github.damontecres.wholphin.debug", "Wholphin", R.drawable.ic_wholphin_white),
            Triple("org.jellyfin.androidtv", "Jellyfin", R.drawable.ic_jellyfin_white),
            Triple("org.jellyfin.androidtv.debug", "Jellyfin", R.drawable.ic_jellyfin_white),
        )
        val addedLabels = mutableSetOf<String>()
        var addedAny = false
        for ((pkg, label, iconRes) in candidates) {
            if (label in addedLabels) continue
            val intent = packageManager.getLeanbackLaunchIntentForPackage(pkg)
                ?: packageManager.getLaunchIntentForPackage(pkg)
                ?: continue
            addedLabels.add(label)
            if (addedAny) launchPlayerRow.addView(spaceX(10))
            val btn = makeTvButton("Open $label", iconRes = iconRes) {
                try {
                    startActivity(intent)
                } catch (_: Exception) {
                    goHome()
                }
            }
            launchPlayerRow.addView(btn.root)
            if (previouslyFocusedLabel == "Open $label") btn.root.requestFocus()
            addedAny = true
        }
        if (addedAny) launchPlayerRow.addView(spaceX(10))
        val homeBtn = makeTvButton("TV Home") { goHome() }
        launchPlayerRow.addView(homeBtn.root)
        if (previouslyFocusedLabel == "TV Home") homeBtn.root.requestFocus()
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
        updateSchemeUi()
    }

    private fun updateSchemeUi() {
        setTvButtonSelected(httpButton, !useHttps)
        setTvButtonSelected(httpsButton, useHttps)
        schemePrefixText.text = if (useHttps) "https://" else "http://"
    }

    private fun saveServerSettings(): Boolean {
        val defaultScheme = if (useHttps) "https" else "http"
        val normalized = ServerUrl.normalize(serverUrlInput.text?.toString(), defaultScheme)
        return when (normalized) {
            is ServerUrl.Result.Invalid -> {
                setNote(serverErrorText, normalized.reason, isError = true)
                false
            }

            is ServerUrl.Result.Valid -> {
                val (parsedHttps, parsedHost) = ServerUrl.splitScheme(normalized.normalized)
                useHttps = parsedHttps
                updateSchemeUi()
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
                setNote(serverErrorText, "Saved.", isError = false)
                LiveMuteBridge.notifyConfigChanged()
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

        setTvButtonEnabled(signInButton, false)
        setNote(authNoteText, "Requesting Quick Connect code...", isError = false)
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
                        setTvButtonEnabled(signInButton, true)
                        setNote(authNoteText, "Enable Quick Connect in Jellyfin Dashboard -> General.", isError = true)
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
                    setTvButtonEnabled(signInButton, true)
                    quickConnectCodeText.text = formattedCode
                    quickConnectCodeText.visibility = View.VISIBLE
                    setNote(authNoteText, "Approve this code in Jellyfin -> Quick Connect.", isError = false)
                }
                scheduleQuickConnectPoll(gen, serverUrl, initiated.secret, deviceName, deviceId)
            } catch (ex: Exception) {
                runOnUiThread {
                    if (authGeneration.get() != gen) return@runOnUiThread
                    setTvButtonEnabled(signInButton, true)
                    setNote(authNoteText, ex.message ?: "Could not reach Jellyfin.", isError = true)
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
                    setNote(authNoteText, "Code expired. Request a new code.", isError = true)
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
                        client.logoutBestEffort(serverUrl, auth.accessToken, deviceName, deviceId)
                        cancelQuickConnectPoll()
                        return@scheduleWithFixedDelay
                    }
                    store.saveToken(serverUrl, auth.accessToken)
                    store.userName = auth.userName
                    cancelQuickConnectPoll()
                    LiveMuteBridge.notifyConfigChanged()
                    runOnUiThread {
                        quickConnectCodeText.visibility = View.GONE
                        setNote(authNoteText, "", isError = false)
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
        LiveMuteBridge.notifyConfigChanged()
        setNote(authNoteText, "", isError = false)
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
        bindKeyButton.labelView.text = "Press Remote Button..."
        setNote(keyNoteText, "Press an unused remote key (Back cancels).", isError = false)
    }

    private fun setLiveMutePad(padMs: Long) {
        store.liveMutePadMs = padMs
        LiveMuteBridge.notifyConfigChanged()
        refreshUi()
    }

    private fun runTestTvMute() {
        val bridged = LiveMuteBridge.onRunMuteTest
        if (bridged != null) {
            setTvButtonEnabled(testMuteButton, false)
            bridged.invoke(
                { start ->
                    if (!start.started) {
                        setTvButtonEnabled(testMuteButton, true)
                    }
                    setNote(liveMuteNoteText, start.message, isError = !start.started || start.fixedVolume || !start.mutedNow)
                },
                { problem, finalMsg ->
                    setTvButtonEnabled(testMuteButton, true)
                    setNote(liveMuteNoteText, finalMsg, isError = problem)
                },
            )
            return
        }

        if (testMuteActive) return
        val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager
        if (am == null) {
            setNote(liveMuteNoteText, "AudioManager is unavailable on this device.", isError = true)
            return
        }
        val fixedVolume = try {
            am.isVolumeFixed
        } catch (_: Exception) {
            false
        }
        val wasMuted = try {
            am.isStreamMute(AudioManager.STREAM_MUSIC)
        } catch (_: Exception) {
            false
        }
        testMuteActive = true
        testMuteRestoreUnmute = !wasMuted
        if (testMuteRestoreUnmute) {
            store.cleanyfinOwnsMute = true
        }
        setTvButtonEnabled(testMuteButton, false)
        try {
            am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0)
        } catch (_: Exception) {
            testMuteActive = false
            testMuteRestoreUnmute = false
            if (!wasMuted) store.cleanyfinOwnsMute = false
            setTvButtonEnabled(testMuteButton, true)
            setNote(liveMuteNoteText, "Android refused to mute media audio on this device.", isError = true)
            return
        }
        val mutedNow = try {
            am.isStreamMute(AudioManager.STREAM_MUSIC)
        } catch (_: Exception) {
            false
        }
        if (!mutedNow) {
            testMuteRestoreUnmute = false
            store.cleanyfinOwnsMute = false
        }
        val msg = when {
            fixedVolume -> "TV reports fixed volume (likely HDMI-CEC or bitstream passthrough). Testing mute for 2 seconds..."
            !mutedNow -> "Android reported media audio is still unmuted (likely fixed volume or passthrough). Switch TV audio output to PCM."
            else -> "TV media audio muted for 2 seconds. If you still hear sound, switch TV audio output to PCM."
        }
        setNote(liveMuteNoteText, msg, isError = fixedVolume || !mutedNow)

        testMuteRestoreRunnable?.let { mainHandler.removeCallbacks(it) }
        val restore = Runnable {
            restoreTestMuteIfNeeded()
            setTvButtonEnabled(testMuteButton, true)
            val finalMsg = if (fixedVolume || !mutedNow) {
                "Mute test finished. This TV reports fixed or passthrough audio; switch TV audio output to PCM for live muting."
            } else {
                "Mute test finished and audio restored. Ready to test live on a movie."
            }
            setNote(liveMuteNoteText, finalMsg, isError = fixedVolume || !mutedNow)
        }
        testMuteRestoreRunnable = restore
        mainHandler.postDelayed(restore, 2_000L)
    }

    private fun restoreTestMuteIfNeeded() {
        testMuteRestoreRunnable?.let { mainHandler.removeCallbacks(it) }
        testMuteRestoreRunnable = null
        if (!testMuteActive) return
        val shouldUnmute = testMuteRestoreUnmute
        testMuteActive = false
        testMuteRestoreUnmute = false
        if (shouldUnmute) {
            try {
                val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager
                am?.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_UNMUTE, 0)
                if (am != null && !am.isStreamMute(AudioManager.STREAM_MUSIC)) {
                    store.cleanyfinOwnsMute = false
                }
            } catch (_: Exception) {
                // Best-effort restore.
            }
        }
    }

    private fun openAccessibilitySettings() {
        try {
            startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
        } catch (_: Exception) {
            setNote(keyNoteText, "Open TV Settings -> Accessibility -> Cleanyfin Quick-Mark.", isError = true)
        }
    }

    private fun runTestQuickMark() {
        val serverUrl = store.serverUrl
        if (serverUrl.isBlank() || !store.hasStoredTokenFor(serverUrl)) {
            setNote(keyNoteText, "Sign in first.", isError = true)
            return
        }
        setTvButtonEnabled(testMarkButton, false)
        setNote(keyNoteText, "Sending test mark...", isError = false)

        val targetDevice = store.targetDeviceName.ifBlank { null }
        val deviceName = store.clientDeviceName()
        val deviceId = store.getOrCreateDeviceId()

        ioExecutor.execute {
            val token = store.loadToken(serverUrl)
            if (token.isNullOrBlank()) {
                runOnUiThread {
                    setTvButtonEnabled(testMarkButton, true)
                    refreshUi()
                    setNote(keyNoteText, "Sign in again with Quick Connect.", isError = true)
                }
                return@execute
            }
            val outcome = client.quickCapture(
                serverUrl = serverUrl,
                token = token,
                mode = "both",
                targetDeviceName = targetDevice,
                clientDeviceName = deviceName,
                clientDeviceId = deviceId,
            )
            runOnUiThread {
                setTvButtonEnabled(testMarkButton, true)
                when (outcome) {
                    is JellyfinClient.QuickCaptureOutcome.Marked,
                    is JellyfinClient.QuickCaptureOutcome.AlreadyMarked,
                    -> setNote(keyNoteText, "Marked active playback.", isError = false)

                    is JellyfinClient.QuickCaptureOutcome.HandoffArmed ->
                        setNote(keyNoteText, "Marked and phone remote handoff armed.", isError = false)

                    is JellyfinClient.QuickCaptureOutcome.AuthExpired -> {
                        store.clearToken()
                        refreshUi()
                        setNote(keyNoteText, "Session expired. Sign in again.", isError = true)
                    }

                    is JellyfinClient.QuickCaptureOutcome.Refused ->
                        setNote(keyNoteText, outcome.message, isError = true)

                    is JellyfinClient.QuickCaptureOutcome.TransientError ->
                        setNote(keyNoteText, outcome.message, isError = true)
                }
            }
        }
    }
}
