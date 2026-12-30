package com.cleanyfin.tvcompanion

import android.accessibilityservice.AccessibilityServiceInfo
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.Rect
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
 *   and gentle 1.04x lift (see allowFocusGrowth); selected toggles use a calm warm tint so focus never competes.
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

    private lateinit var scrollView: ScrollView
    private lateinit var root: LinearLayout
    private lateinit var phoneSection: LinearLayout
    private lateinit var setupSection: LinearLayout
    private lateinit var settingsRow: LinearLayout
    private lateinit var tvNameSection: LinearLayout
    private lateinit var keySection: LinearLayout
    private lateinit var settingsButton: TvButton
    private lateinit var settingsStatusText: TextView
    private val phonePageButtons = mutableMapOf<PhonePage, TvButton>()
    private lateinit var phonePageCaption: TextView
    private lateinit var phoneQrImage: ImageView
    private lateinit var phoneUrlText: TextView
    private lateinit var findTvButton: TvButton
    private lateinit var tvNameNoteText: TextView
    private lateinit var tvNameValue: TextView
    private lateinit var tvAppRow: LinearLayout
    private lateinit var statusSection: LinearLayout
    private lateinit var readyDot: View
    private lateinit var readyTitleText: TextView
    private val statusDots = mutableListOf<View>()
    private val statusValues = mutableListOf<TextView>()
    private var pluginStatus: JellyfinClient.PluginStatus? = null
    private var pluginStatusFor: Long = -1L
    private var connectedPlayers: List<JellyfinClient.TvName>? = null
    private lateinit var tvNameList: LinearLayout
    private val tvNameButtons = mutableMapOf<String, TvButton>()
    private var tvNamesLookedUpFor: Long = -1L
    private lateinit var anyViewerButton: TvButton
    private lateinit var ownViewerButton: TvButton
    private lateinit var viewerCaptionText: TextView
    private var phonePage: PhonePage = PhonePage.MARK
    private var renderedPhoneUrl: String = ""
    private var settingsExpanded: Boolean = false
    private var setupWasComplete: Boolean? = null

    private var initialFocusApplied: Boolean = false

    @Volatile
    private var pollFuture: ScheduledFuture<*>? = null
    private var pollDeadlineMs: Long = 0L
    private val authGeneration = AtomicLong(0L)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = SecureTokenStore(this)
        recoverOrphanedMuteIfServiceStopped()
        setContentView(withMoreBelowCue(buildUi().also { allowFocusGrowth(it) }))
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
        checkConnections()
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
            bindKeyButton.labelView.text = "Choose button"
        }
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun buildUi(): View {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#0E0E10"))
            isFillViewport = true
            descendantFocusability = ViewGroup.FOCUS_AFTER_DESCENDANTS
            // Content fades out where the page continues. ScrollView also keeps the focused
            // button clear of the faded strip, so the "More below" label never covers it.
            isVerticalFadingEdgeEnabled = true
            setFadingEdgeLength(dp(76))
        }
        val outer = FrameLayout(this).apply {
            setPadding(dp(44), dp(32), dp(44), dp(44))
        }
        scrollView = scroll
        scroll.addView(outer)

        val maxColWidthPx = minOf(
            dp(700),
            (resources.displayMetrics.widthPixels - dp(88)).coerceAtLeast(dp(320)),
        )
        root = LinearLayout(this).apply {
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
                text = "Cleanyfin"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 22f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        headerSummaryText = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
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
        readyDot = View(this).apply {
            layoutParams = LinearLayout.LayoutParams(dp(9), dp(9)).apply {
                rightMargin = dp(8)
            }
        }
        readyHeader.addView(readyDot)
        readyTitleText = TextView(this).apply {
            setTextColor(Color.parseColor("#F5F5F7"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
            setTypeface(typeface, Typeface.BOLD)
        }
        readyHeader.addView(readyTitleText)
        readyMetaText = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(dp(12), 0, 0, 0)
        }
        readyHeader.addView(readyMetaText)
        readySection.addView(readyHeader)

        launchPlayerRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        readySection.addView(launchPlayerRow)
        root.addView(readySection)

        phoneSection = buildPhoneSection()
        root.addView(phoneSection)

        // Once setup is finished it stays behind this one button.
        settingsRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, dp(16), 0, dp(18))
        }
        settingsButton = makeTvButton("Settings") {
            settingsExpanded = !settingsExpanded
            refreshUi()
            // Bring the settings themselves into view, not just the button that opened them.
            if (settingsExpanded) checkConnections()
            if (settingsExpanded) scrollView.post { scrollView.smoothScrollTo(0, settingsRow.top - dp(44)) }
        }
        settingsRow.addView(settingsButton.root)
        settingsStatusText = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(dp(16), 0, 0, 0)
        }
        settingsRow.addView(settingsStatusText)
        root.addView(settingsRow)

        setupSection = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        root.addView(setupSection)

        statusSection = buildStatusSection()
        setupSection.addView(statusSection)

        // ---- 1. Server ----
        setupSection.addView(makeDivider())
        val serverSec = makeSection("1. Jellyfin server")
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

        val serverBtnRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        saveServerButton = makeTvButton("Save") { saveServerSettings() }
        serverBtnRow.addView(saveServerButton.root)
        serverSec.addView(serverBtnRow)

        serverErrorText = makeNoteText()
        serverSec.addView(serverErrorText)
        setupSection.addView(serverSec)

        // ---- 2. Account ----
        setupSection.addView(makeDivider())
        val authSec = makeSection("2. Sign in")
        quickConnectCodeText = TextView(this).apply {
            setTextColor(Color.parseColor("#D9B26A"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 34f)
            setTypeface(Typeface.MONOSPACE, Typeface.BOLD)
            setPadding(0, dp(2), 0, dp(8))
            visibility = View.GONE
        }
        authSec.addView(quickConnectCodeText)

        val authRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        signInButton = makeTvButton("Sign in with a code", iconRes = R.drawable.ic_jellyfin_white) {
            startQuickConnect()
        }
        signOutButton = makeTvButton("Sign out") { signOut() }
        authRow.addView(signInButton.root)
        authRow.addView(spaceX(10))
        authRow.addView(signOutButton.root)
        authSec.addView(authRow)

        authNoteText = makeNoteText()
        authSec.addView(authNoteText)
        setupSection.addView(authSec)

        // ---- 3. Remote Access ----
        setupSection.addView(makeDivider())
        val svcSec = makeSection("3. Allow the remote button")
        svcSec.addView(
            makeCaption(
                "In Android's Accessibility settings, turn on Cleanyfin Quick-Mark. " +
                    "It listens for the one remote button you choose and cannot read your screen.",
            ),
        )
        val svcRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        openAccessibilityButton = makeTvButton("Open Accessibility settings") { openAccessibilitySettings() }
        svcRow.addView(openAccessibilityButton.root)
        svcSec.addView(svcRow)
        setupSection.addView(svcSec)

        // ---- 4. Remote Button & Mode ----
        setupSection.addView(makeDivider())
        val keySec = makeSection("4. Choose a remote button")
        keySec.addView(makeCaption("Pick a button you don't normally use. You will press it while watching to mark a scene."))
        val keyRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(10)
            }
        }
        bindKeyButton = makeTvButton("Choose button") { toggleBindCapture() }
        clearKeyButton = makeTvButton("Clear") {
            stopButtonCapture()
            store.clearTriggerButton()
            refreshUi()
        }
        testMarkButton = makeTvButton("Send a test mark") { runTestQuickMark() }
        keyRow.addView(bindKeyButton.root)
        keyRow.addView(spaceX(10))
        keyRow.addView(clearKeyButton.root)
        keyRow.addView(spaceX(10))
        keyRow.addView(testMarkButton.root)
        keySec.addView(keyRow)

        val modeRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        modeModalButton = makeTvButton("Show a menu") {
            store.triggerMode = SecureTokenStore.MODE_MODAL
            refreshUi()
        }
        modeInstantButton = makeTvButton("Mark instantly") {
            store.triggerMode = SecureTokenStore.MODE_INSTANT
            refreshUi()
        }
        modeRow.addView(modeModalButton.root)
        modeRow.addView(spaceX(10))
        modeRow.addView(modeInstantButton.root)
        keySec.addView(modeRow)

        modeCaptionText = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
            setPadding(0, dp(8), 0, 0)
        }
        keySec.addView(modeCaptionText)

        keyNoteText = makeNoteText()
        keySec.addView(keyNoteText)
        setupSection.addView(keySec)
        keySection = keySec

        // ---- This TV: its name, and whose movies count ----
        tvNameSection = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        tvNameSection.addView(makeDivider())
        val tvSec = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(0, dp(16), 0, dp(18))
        }
        val tvHeader = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, 0, 0, dp(10))
        }
        tvHeader.addView(
            TextView(this).apply {
                text = "This TV's name in Jellyfin"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        tvNameValue = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            gravity = Gravity.END
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        tvHeader.addView(tvNameValue)
        tvSec.addView(tvHeader)
        tvSec.addView(makeCaption("Jellyfin gives every player a name. Choose the one that belongs to the TV you're looking at. Cleanyfin then ignores movies playing in other rooms."))
        tvNameList = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            visibility = View.GONE
        }
        tvSec.addView(tvNameList)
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
            hint = "The TV's name in Jellyfin"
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

        // What to do comes before the ways to look again or type.
        tvNameNoteText = makeNoteText().apply { setPadding(0, 0, 0, dp(2)) }
        tvSec.addView(tvNameNoteText)
        tvAppRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, dp(8), 0, 0)
            visibility = View.GONE
        }
        tvSec.addView(tvAppRow)

        val tvNameRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, dp(10), 0, 0)
        }
        findTvButton = makeTvButton("Check again") { checkConnections() }
        tvNameRow.addView(findTvButton.root)
        tvNameRow.addView(spaceX(10))
        // Typing on a remote is the fallback, so the field stays out of the way until asked for.
        val typeRow = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(0, dp(12), 0, 0)
            visibility = View.GONE
        }
        tvNameRow.addView(
            makeTvButton("Type a name") {
                val opening = typeRow.visibility != View.VISIBLE
                typeRow.visibility = if (opening) View.VISIBLE else View.GONE
                if (opening) deviceFilterInput.requestFocus()
            }.root,
        )
        tvSec.addView(tvNameRow)
        typeRow.addView(filterBar)
        typeRow.addView(
            makeTvButton("Save name") { saveTvName(deviceFilterInput.text?.toString().orEmpty()) }.root,
            LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT),
        )
        tvSec.addView(typeRow)

        tvSec.addView(makeCaption("Whose movies Cleanyfin works on").apply { setPadding(0, dp(16), 0, dp(8)) })
        val viewerRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        anyViewerButton = makeTvButton("Anyone on this TV") { setFollowAnyViewer(true) }
        ownViewerButton = makeTvButton("Only my account") { setFollowAnyViewer(false) }
        viewerRow.addView(anyViewerButton.root)
        viewerRow.addView(spaceX(10))
        viewerRow.addView(ownViewerButton.root)
        tvSec.addView(viewerRow)
        viewerCaptionText = makeCaption("").apply { setPadding(0, dp(8), 0, 0) }
        tvSec.addView(viewerCaptionText)
        tvNameSection.addView(tvSec)
        setupSection.addView(tvNameSection)

        // Optional section: Live Profanity Muting (Experimental)
        setupSection.addView(makeDivider())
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
                text = "Mute words on this TV (experimental)"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
            },
        )
        liveMuteStatusValue = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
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
            setNote(liveMuteNoteText, "Word muting is on. Start a movie that has muted words marked to try it.", isError = false)
            refreshUi()
        }
        testMuteButton = makeTvButton("Test a 2-second mute") { runTestTvMute() }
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
                text = "Mute a little early and late"
                setTextColor(Color.parseColor("#A6A6AE"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
                setPadding(0, 0, dp(12), 0)
            },
        )
        pad0Button = makeTvButton("0 s") { setLiveMutePad(0L) }
        pad250Button = makeTvButton("0.25 s") { setLiveMutePad(250L) }
        pad500Button = makeTvButton("0.5 s") { setLiveMutePad(500L) }
        padRow.addView(pad0Button.root)
        padRow.addView(spaceX(10))
        padRow.addView(pad250Button.root)
        padRow.addView(spaceX(10))
        padRow.addView(pad500Button.root)
        muteSec.addView(padRow)

        liveMuteCaptionText = TextView(this).apply {
            setTextColor(Color.parseColor("#A6A6AE"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
            setPadding(0, dp(8), 0, 0)
        }
        muteSec.addView(liveMuteCaptionText)

        liveMuteNoteText = makeNoteText()
        muteSec.addView(liveMuteNoteText)
        setupSection.addView(muteSec)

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
            setTextColor(Color.parseColor("#A6A6AE"))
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
        onFocused: (() -> Unit)? = null,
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
            if (!hasFocus && !v.isEnabled) v.isFocusable = false
            applyTvButtonVisual(btn, focused = hasFocus)
            // Wide buttons grow by the same few pixels as small ones, not by a full 4%.
            val scale = if (hasFocus) 1f + minOf(0.04f, dp(8).toFloat() / v.width.coerceAtLeast(1)) else 1f
            v.animate().scaleX(scale).scaleY(scale).setDuration(90L).start()
            v.elevation = if (hasFocus) dp(6).toFloat() else 0f
            // Keep the focused button and its heading clear of the edges, which some TVs crop.
            if (hasFocus) {
                v.post { v.requestRectangleOnScreen(Rect(0, -dp(80), v.width, v.height + dp(48))) }
                onFocused?.invoke()
            }
        }
        container.setOnClickListener {
            if (container.isEnabled) onClick()
        }
        return btn
    }

    private fun setTvButtonEnabled(btn: TvButton, enabled: Boolean) {
        btn.root.isEnabled = enabled
        // A button that greys out while it works keeps the highlight, so focus doesn't jump elsewhere.
        btn.root.isFocusable = enabled || btn.root.isFocused
        applyTvButtonVisual(btn, focused = btn.root.isFocused)
    }

    private fun setTvButtonSelected(btn: TvButton, selected: Boolean) {
        btn.selected = selected
        btn.root.setBackgroundResource(if (selected) R.drawable.btn_tv_selected else R.drawable.btn_tv)
        applyTvButtonVisual(btn, focused = btn.root.isFocused)
    }

    private fun applyTvButtonVisual(btn: TvButton, focused: Boolean) {
        val fg = when {
            !btn.root.isEnabled -> Color.parseColor(if (focused) "#8A8A92" else "#54545C")
            focused -> Color.parseColor("#101012")
            btn.selected -> Color.parseColor("#E3B76B")
            else -> Color.parseColor("#E5E5EA")
        }
        btn.labelView.setTextColor(fg)
        btn.iconView?.setColorFilter(fg)
    }

    private fun makeCaption(caption: String): TextView = TextView(this).apply {
        text = caption
        setTextColor(Color.parseColor("#A6A6AE"))
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
        setPadding(0, 0, 0, dp(10))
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
            bindKeyButton.labelView.text = "Choose button"
        }
        setTvButtonEnabled(clearKeyButton, hasButton)
        setTvButtonEnabled(testMarkButton, signedIn && hasServer)

        setTvButtonSelected(modeModalButton, isModalMode)
        setTvButtonSelected(modeInstantButton, !isModalMode)
        modeCaptionText.text = if (isModalMode) {
            "Press the button to open a small menu over the movie. Hold it to show a QR code for your phone."
        } else {
            "Press the button to mark that moment without a menu. Hold it to open the menu."
        }

        settingsButton.labelView.text = if (settingsExpanded) "Hide settings" else "Settings"
        settingsStatusText.text = when {
            settingsExpanded -> ""
            pluginStatus == JellyfinClient.PluginStatus.NOT_FOUND -> "Open Settings to see how to turn Cleanyfin on in Jellyfin."
            store.targetDeviceName.isBlank() -> "Open Settings to choose this TV's name in Jellyfin."
            store.liveMuteEnabled -> "Word muting on this TV is on."
            else -> "Word muting on this TV is off."
        }

        val stepDone = listOf(hasServer, signedIn, svcActive, hasButton)
        updateStepDots(stepDone)
        val doneCount = stepDone.count { it }

        if (doneCount == 4) {
            val who = store.userName.ifBlank { "Signed in" }
            headerSummaryText.text = "Press ${currentBoundKeyLabel().substringBefore(" (code")} on your remote while watching to mark a scene."
            readyMetaText.text = "Signed in as $who"
            val (tone, title) = readiness()
            readyTitleText.text = title
            readyDot.background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(Color.parseColor(tone.color))
            }
            populateLaunchButtons()
            readySection.visibility = View.VISIBLE
        } else {
            readySection.visibility = View.GONE
            headerSummaryText.text = "Mark scenes to skip or mute while you watch. Setup: $doneCount of 4 steps done."
        }

        updateLayoutForSetup(complete = doneCount == 4, hasServer = hasServer)
        updatePhoneQr()
        updateStatus(hasServer = hasServer, signedIn = signedIn)

        val liveMuteOn = store.liveMuteEnabled
        val hasTargetDevice = store.targetDeviceName.isNotBlank()
        tvNameValue.text = store.targetDeviceName.ifBlank { "Not chosen" }
        val anyViewer = store.followAnyViewer
        setTvButtonEnabled(findTvButton, signedIn)
        for ((name, btn) in tvNameButtons) {
            setTvButtonSelected(btn, name.equals(store.targetDeviceName, ignoreCase = true))
        }
        // Once per sign-in, look without being asked, so the choice is ready or already made.
        if (signedIn && tvNamesLookedUpFor != authGeneration.get()) checkConnections()
        setTvButtonSelected(anyViewerButton, anyViewer)
        setTvButtonSelected(ownViewerButton, !anyViewer)
        val me = store.userName.ifBlank { "the signed-in account" }
        viewerCaptionText.text = when {
            !anyViewer -> "Marking and word muting only work while $me is the one watching."
            !hasTargetDevice -> "This needs the TV's name, which you choose above. Until then, Cleanyfin only works on movies played by $me."
            else -> "The remote button marks whatever is playing on this TV. Word muting uses the filters of the person watching. You must be signed in to Cleanyfin as a Jellyfin administrator."
        }
        val padMs = store.liveMutePadMs
        setTvButtonSelected(liveMuteOffButton, !liveMuteOn)
        setTvButtonSelected(liveMuteOnButton, liveMuteOn)
        setTvButtonEnabled(liveMuteOnButton, signedIn && hasServer && svcActive && hasTargetDevice)
        setTvButtonSelected(pad0Button, padMs == 0L)
        setTvButtonSelected(pad250Button, padMs == 250L)
        setTvButtonSelected(pad500Button, padMs == 500L)
        val liveText = LiveMuteBridge.liveStatus.ifBlank { if (liveMuteOn) "On" else "Off" }
        liveMuteStatusValue.text = if (liveMuteOn) liveText else "Off"
        liveMuteCaptionText.text = when {
            !svcActive -> "To use this, first finish steps 1 to 3 on this screen: server, sign-in and the remote button."
            !hasTargetDevice -> "First choose this TV's name in Jellyfin, above."
            else -> "Mutes words using the rules of the person watching. If the test doesn't silence your sound, change the TV's audio output to PCM, because Android can't mute Dolby or DTS sent straight to a soundbar or receiver."
        }
    }

    /**
     * Finished setup: launch buttons, phone pages, then a Settings button that reveals the steps.
     * Unfinished setup: the steps come first, and the phone pages follow once a server is saved.
     */
    private fun updateLayoutForSetup(complete: Boolean, hasServer: Boolean) {
        val justFinished = setupWasComplete == false && complete
        setupWasComplete = complete
        if (justFinished) settingsExpanded = false

        settingsRow.visibility = if (complete) View.VISIBLE else View.GONE
        setupSection.visibility = if (!complete || settingsExpanded) View.VISIBLE else View.GONE
        phoneSection.visibility = if (hasServer) View.VISIBLE else View.GONE

        val phoneIsFirst = root.indexOfChild(phoneSection) < root.indexOfChild(setupSection)
        if (phoneIsFirst != complete) {
            root.removeView(phoneSection)
            val index = if (complete) root.indexOfChild(settingsRow) else root.childCount
            root.addView(phoneSection, index)
        }

        // Choosing this TV needs a sign-in, so it follows the steps until they're done and leads after.
        val tvIsFirst = setupSection.indexOfChild(tvNameSection) == 1
        if (tvIsFirst != complete) {
            setupSection.removeView(tvNameSection)
            setupSection.addView(tvNameSection, if (complete) 1 else setupSection.indexOfChild(keySection) + 1)
        }
        if (justFinished) focusPrimaryAction()
    }

    /** TVs show no scroll bar until you scroll, so say plainly when the page continues below. */
    private fun withMoreBelowCue(content: View): View {
        val frame = FrameLayout(this).apply { setBackgroundColor(Color.parseColor("#0E0E10")) }
        frame.addView(content)
        val cue = TextView(this).apply {
            text = "More below  \u25BE"
            setTextColor(Color.parseColor("#F5F5F7"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            setPadding(dp(16), dp(6), dp(16), dp(6))
            background = GradientDrawable().apply {
                cornerRadius = dp(16).toFloat()
                setColor(Color.parseColor("#2C2C32"))
            }
            visibility = View.INVISIBLE
            layoutParams = FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT,
                FrameLayout.LayoutParams.WRAP_CONTENT,
                Gravity.BOTTOM or Gravity.END,
            ).apply {
                bottomMargin = dp(20)
                rightMargin = dp(44)
            }
        }
        frame.addView(cue)
        val update = {
            // The page's own bottom margin is not worth pointing at.
            val hidden = scrollView.getChildAt(0).height - scrollView.height - scrollView.scrollY
            val wanted = if (hidden > dp(44)) View.VISIBLE else View.INVISIBLE
            if (cue.visibility != wanted) cue.visibility = wanted
        }
        scrollView.setOnScrollChangeListener { _, _, _, _, _ -> update() }
        scrollView.viewTreeObserver.addOnGlobalLayoutListener { update() }
        return frame
    }

    private fun buildPhoneSection(): LinearLayout {
        val sec = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        sec.addView(makeDivider())
        sec.addView(
            TextView(this).apply {
                text = "Open on your phone or computer"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
                setPadding(0, dp(16), 0, dp(12))
            },
        )
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, 0, 0, dp(18))
        }
        val left = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                rightMargin = dp(28)
            }
        }
        for (page in PhonePage.entries) {
            val btn = makeTvButton(page.label, onFocused = { showPhonePage(page) }) { showPhonePage(page) }
            btn.root.layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply { bottomMargin = dp(8) }
            phonePageButtons[page] = btn
            left.addView(btn.root)
        }
        // Three lines are reserved so the page doesn't shift as focus moves between buttons.
        phonePageCaption = makeCaption("").apply { minLines = 3 }
        left.addView(phonePageCaption)
        row.addView(left)

        val right = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(dp(270), LinearLayout.LayoutParams.WRAP_CONTENT)
        }
        phoneQrImage = ImageView(this).apply {
            layoutParams = LinearLayout.LayoutParams(dp(176), dp(176))
            scaleType = ImageView.ScaleType.FIT_CENTER
        }
        right.addView(phoneQrImage)
        phoneUrlText = TextView(this).apply {
            setTextColor(Color.parseColor("#D9B26A"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            typeface = Typeface.MONOSPACE
            gravity = Gravity.CENTER
            setPadding(0, dp(8), 0, 0)
        }
        right.addView(phoneUrlText)
        row.addView(right)
        sec.addView(row)
        return sec
    }

    private fun showPhonePage(page: PhonePage) {
        phonePage = page
        updatePhoneQr()
    }

    private fun updatePhoneQr() {
        for ((page, btn) in phonePageButtons) setTvButtonSelected(btn, page == phonePage)
        phonePageCaption.text = phonePage.description
        if (store.serverUrl.isBlank()) return
        val url = phonePage.urlFor(store.serverUrl)
        if (url == renderedPhoneUrl) return
        renderedPhoneUrl = url
        phoneUrlText.text = url
        val bitmap = QrEncoder.renderBitmap(url, targetSizePx = dp(176))
        phoneQrImage.setImageBitmap(bitmap)
        phoneQrImage.contentDescription = "QR code for $url"
        phoneQrImage.visibility = if (bitmap != null) View.VISIBLE else View.GONE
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
            val btn = makeTvButton("Open $label", iconRes = iconRes, onFocused = ::scrollToTop) {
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
        val homeBtn = makeTvButton("TV home", onFocused = ::scrollToTop) { goHome() }
        launchPlayerRow.addView(homeBtn.root)
        if (previouslyFocusedLabel == "TV home") homeBtn.root.requestFocus()
    }

    /** The launch buttons are the first thing to focus, so show the heading above them too. */
    private fun scrollToTop() {
        scrollView.post { scrollView.smoothScrollTo(0, 0) }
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
                if (changedServer) {
                    authGeneration.incrementAndGet()
                    clearTvNameList()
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
                    setNote(authNoteText, "On your phone or computer, open Jellyfin, go to your user menu, select Quick Connect and enter this code.", isError = false)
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
        clearTvNameList()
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
        bindKeyButton.labelView.text = "Press a remote button..."
        setNote(keyNoteText, "Press an unused remote key (Back cancels).", isError = false)
    }

    private fun setFollowAnyViewer(anyone: Boolean) {
        store.followAnyViewer = anyone
        LiveMuteBridge.notifyConfigChanged()
        refreshUi()
    }

    private fun saveTvName(name: String) {
        store.targetDeviceName = name
        deviceFilterInput.setText(store.targetDeviceName)
        setNote(tvNameNoteText, if (name.isBlank()) "Name removed." else "Saved. Cleanyfin now works on movies playing on \"${store.targetDeviceName}\".", isError = false)
        LiveMuteBridge.notifyConfigChanged()
        refreshUi()
    }

    /** Removing a focused button makes Android jump to the top of the screen, so focus moves first. */
    private fun clearTvNameList() {
        if ((tvNameList.hasFocus() || tvAppRow.hasFocus()) && !findTvButton.root.requestFocus()) deviceFilterInput.requestFocus()
        tvNameList.visibility = View.GONE
        tvNameList.removeAllViews()
        tvAppRow.visibility = View.GONE
        tvAppRow.removeAllViews()
        tvNameButtons.clear()
        connectedPlayers = null
        setNote(tvNameNoteText, "", isError = false)
    }

    /** Asks Jellyfin whether Cleanyfin is on and which players are connected, for the status and the list of names. */
    private fun checkConnections() {
        val serverUrl = store.serverUrl
        if (!store.hasStoredTokenFor(serverUrl)) return
        val gen = authGeneration.get()
        ioExecutor.execute {
            val token = store.loadToken(serverUrl)
            val status = if (token.isNullOrBlank()) {
                JellyfinClient.PluginStatus.SIGN_IN_EXPIRED
            } else {
                client.fetchPluginStatus(serverUrl, token, store.clientDeviceName(), store.getOrCreateDeviceId())
            }
            runOnUiThread {
                if (isFinishing || isDestroyed || authGeneration.get() != gen) return@runOnUiThread
                pluginStatus = status
                pluginStatusFor = gen
                refreshUi()
            }
        }
        findTvNames()
    }

    private fun buildStatusSection(): LinearLayout {
        val sec = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(0, dp(16), 0, dp(18))
        }
        sec.addView(
            TextView(this).apply {
                text = "Is Cleanyfin working?"
                setTextColor(Color.parseColor("#F5F5F7"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                setTypeface(typeface, Typeface.BOLD)
                setPadding(0, 0, 0, dp(12))
            },
        )
        for (label in listOf("In Jellyfin", "On this TV", "Skipping scenes")) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                setPadding(0, 0, 0, dp(10))
            }
            val dot = View(this).apply {
                layoutParams = LinearLayout.LayoutParams(dp(8), dp(8)).apply {
                    topMargin = dp(6)
                    rightMargin = dp(10)
                }
            }
            row.addView(dot)
            row.addView(
                TextView(this).apply {
                    text = label
                    setTextColor(Color.parseColor("#F5F5F7"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
                    layoutParams = LinearLayout.LayoutParams(dp(136), LinearLayout.LayoutParams.WRAP_CONTENT)
                },
            )
            val value = TextView(this).apply {
                setTextColor(Color.parseColor("#C9C9CF"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
            row.addView(value)
            statusDots.add(dot)
            statusValues.add(value)
            sec.addView(row)
        }
        sec.addView(
            makeCaption(
                "The settings below are saved on this TV only. What each person skips is set in Jellyfin: open \"Family filters\" on your phone or computer.",
            ).apply { setPadding(0, dp(4), 0, 0) },
        )
        return sec
    }

    private enum class StatusTone(val color: String) { GOOD("#68B87E"), TODO("#D9B26A"), BAD("#E5837A"), INFO("#6A6A74") }

    private fun setStatus(row: Int, tone: StatusTone, text: String) {
        statusDots[row].background = GradientDrawable().apply {
            shape = GradientDrawable.OVAL
            setColor(Color.parseColor(tone.color))
        }
        statusValues[row].text = text
    }

    /** The start screen's one-line answer. "Ready" only once Jellyfin has confirmed that Cleanyfin is on. */
    private fun readiness(): Pair<StatusTone, String> =
        when (if (pluginStatusFor == authGeneration.get()) pluginStatus else null) {
            null -> StatusTone.INFO to "Checking Jellyfin..."
            JellyfinClient.PluginStatus.ON ->
                if (store.targetDeviceName.isBlank()) StatusTone.TODO to "Almost ready: choose this TV's name in Settings" else StatusTone.GOOD to "Ready"
            JellyfinClient.PluginStatus.ON_BUT_MAY_NOT_MARK -> StatusTone.TODO to "This account may not mark scenes"
            JellyfinClient.PluginStatus.NOT_FOUND -> StatusTone.BAD to "Cleanyfin is off in Jellyfin"
            JellyfinClient.PluginStatus.SIGN_IN_EXPIRED -> StatusTone.BAD to "Sign in to Jellyfin again"
            JellyfinClient.PluginStatus.UNREACHABLE -> StatusTone.BAD to "Can't reach Jellyfin"
            JellyfinClient.PluginStatus.ERROR -> StatusTone.BAD to "Jellyfin answered with an error"
        }

    private fun updateStatus(hasServer: Boolean, signedIn: Boolean) {
        val host = store.serverUrl.removePrefix("http://").removePrefix("https://")
        val known = if (pluginStatusFor == authGeneration.get()) pluginStatus else null
        val who = store.userName.ifBlank { "This account" }
        when {
            !hasServer -> setStatus(0, StatusTone.TODO, "Unknown until you enter your Jellyfin server's address.")
            !signedIn -> setStatus(0, StatusTone.TODO, "Unknown until you sign in to Jellyfin.")
            known == null -> setStatus(0, StatusTone.INFO, "Checking...")
            known == JellyfinClient.PluginStatus.ON -> setStatus(0, StatusTone.GOOD, "On. The Cleanyfin plugin is running on $host.")
            known == JellyfinClient.PluginStatus.ON_BUT_MAY_NOT_MARK ->
                setStatus(0, StatusTone.TODO, "On, but $who isn't allowed to mark scenes. Sign in as a Jellyfin administrator.")
            known == JellyfinClient.PluginStatus.NOT_FOUND ->
                setStatus(0, StatusTone.BAD, "Off. $host doesn't have the Cleanyfin plugin running. In Jellyfin's Dashboard, open Plugins, install or enable Cleanyfin, and restart Jellyfin.")
            known == JellyfinClient.PluginStatus.SIGN_IN_EXPIRED ->
                setStatus(0, StatusTone.BAD, "Your Jellyfin sign-in has expired. Sign out below, then sign in again.")
            known == JellyfinClient.PluginStatus.UNREACHABLE ->
                setStatus(0, StatusTone.BAD, "This TV can't reach $host. Check that Jellyfin is running and that the TV is on your home network.")
            else -> setStatus(0, StatusTone.BAD, "$host answered with an error. Try \"Check again\" in a minute.")
        }

        val name = store.targetDeviceName
        val player = connectedPlayers?.firstOrNull { it.name.equals(name, ignoreCase = true) }
        val app = player?.app?.ifBlank { null }
        when {
            name.isBlank() -> setStatus(1, StatusTone.TODO, "Not set up yet. Choose this TV's name in Jellyfin, below.")
            player?.playing == true -> setStatus(1, StatusTone.GOOD, "Ready. A movie is open on \"$name\"${if (app != null) " in $app" else ""}.")
            player != null -> setStatus(1, StatusTone.GOOD, "Ready. \"$name\" is connected${if (app != null) " through $app" else ""}.")
            else -> setStatus(1, StatusTone.INFO, "Set to \"$name\". Its player app isn't connected to Jellyfin right now, which is normal while the app is closed.")
        }
        setStatus(
            2,
            StatusTone.INFO,
            if (isInstalled(WHOLPHIN)) {
                "Your player does this, and Cleanyfin can't see whether it's on. In Wholphin's settings, set \"Skip commercials behavior\" to \"Skip automatically\"."
            } else {
                "Your player app does this, and Cleanyfin can't see whether it's on. In the player's settings, turn on skipping for commercials."
            },
        )
    }

    private fun isInstalled(packages: List<String>): Boolean = packages.any { launchIntentFor(it) != null }

    private fun launchIntentFor(pkg: String): Intent? =
        packageManager.getLeanbackLaunchIntentForPackage(pkg) ?: packageManager.getLaunchIntentForPackage(pkg)

    /** With no players connected there is nothing to pick from, so offer the likely name and a way to connect one. */
    private fun showNoPlayers() {
        val saved = store.targetDeviceName
        val androidName = Settings.Global.getString(contentResolver, "device_name")?.trim().orEmpty()
        val player = if (isInstalled(WHOLPHIN)) "Wholphin" else if (isInstalled(JELLYFIN_APP)) "Jellyfin" else null
        val open = "open ${player ?: "your Jellyfin player app"} on this TV and start any movie, then come back to this screen"
        if (saved.isNotBlank()) {
            setNote(tvNameNoteText, "No players are connected to Jellyfin right now, so there's no list to show. \"$saved\" is still saved.", isError = false)
        } else {
            setNote(
                tvNameNoteText,
                "No players are connected to Jellyfin right now. That's normal after Jellyfin restarts. " +
                    if (androidName.isNotEmpty()) {
                        "This TV is called \"$androidName\" in Android's settings, and players usually use that name. To be sure, $open."
                    } else {
                        "To see this TV in the list, $open."
                    },
                isError = false,
            )
        }
        if (saved.isBlank() && androidName.isNotEmpty()) {
            tvAppRow.addView(makeTvButton("Use \"$androidName\"") { saveTvName(androidName) }.root)
            tvAppRow.addView(spaceX(10))
        }
        val intent = (WHOLPHIN + JELLYFIN_APP).firstNotNullOfOrNull(::launchIntentFor)
        if (player != null && intent != null) {
            tvAppRow.addView(
                makeTvButton("Open $player") {
                    try {
                        startActivity(intent)
                    } catch (_: Exception) {
                        goHome()
                    }
                }.root,
            )
        }
        tvAppRow.visibility = if (tvAppRow.childCount > 0) View.VISIBLE else View.GONE
        allowFocusGrowth(tvAppRow)
    }

    private fun findTvNames() {
        val serverUrl = store.serverUrl
        val gen = authGeneration.get()
        tvNamesLookedUpFor = gen
        setTvButtonEnabled(findTvButton, false)
        setNote(tvNameNoteText, "Asking Jellyfin...", isError = false)
        ioExecutor.execute {
            val token = store.loadToken(serverUrl)
            val outcome = if (token.isNullOrBlank()) {
                JellyfinClient.TvNamesOutcome.Failed("Sign in to Jellyfin first, under \"2. Sign in\".")
            } else {
                client.fetchTvNames(serverUrl, token, store.clientDeviceName(), store.getOrCreateDeviceId())
            }
            runOnUiThread {
                if (isFinishing || isDestroyed) return@runOnUiThread
                setTvButtonEnabled(findTvButton, store.hasStoredTokenFor(store.serverUrl))
                // Signed out or changed server meanwhile: these names belong to the old one.
                if (authGeneration.get() == gen) showTvNames(outcome)
            }
        }
    }

    private fun showTvNames(outcome: JellyfinClient.TvNamesOutcome) {
        clearTvNameList()
        val names = when (outcome) {
            is JellyfinClient.TvNamesOutcome.Failed -> {
                setNote(tvNameNoteText, outcome.message, isError = true)
                return
            }
            is JellyfinClient.TvNamesOutcome.Ok -> outcome.names
        }
        connectedPlayers = names
        if (names.isEmpty()) {
            showNoPlayers()
            refreshUi()
            return
        }
        // Player apps usually report the name set in Android, so a match needs no picking.
        val own = JellyfinClient.ownTvName(names, Settings.Global.getString(contentResolver, "device_name"))
        val chooseOwn = own != null && !store.hasChosenTvName()
        tvNameList.visibility = View.VISIBLE
        for (tv in names.sortedByDescending { it.name == own }) {
            val detail = listOf(tv.app, if (tv.playing) "playing now" else "").filter { it.isNotBlank() }.joinToString(", ")
            val btn = makeTvButton(if (detail.isBlank()) tv.name else "${tv.name} ($detail)") { saveTvName(tv.name) }
            btn.root.layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply { bottomMargin = dp(8) }
            tvNameButtons[tv.name] = btn
            tvNameList.addView(btn.root)
        }
        allowFocusGrowth(tvNameList)
        if (chooseOwn) {
            saveTvName(own.orEmpty())
            setNote(tvNameNoteText, "Cleanyfin chose \"${own.orEmpty()}\" because that is this TV's name in Android's settings.", isError = false)
        } else {
            val saved = store.targetDeviceName
            if (saved.isNotBlank() && names.none { it.name.equals(saved, ignoreCase = true) }) {
                setNote(tvNameNoteText, "\"$saved\" is saved, but it isn't connected to Jellyfin right now. That's normal while its player app is closed. If you typed the name yourself, check it against the names above.", isError = false)
            } else if (saved.isBlank()) {
                setNote(tvNameNoteText, "Not sure which one? Start any movie on this TV, come back to this screen, and choose the name that says \"playing now\".", isError = false)
            }
            refreshUi()
        }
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
                anyViewer = store.followAnyViewer,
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

    private companion object {
        val WHOLPHIN = listOf("com.github.damontecres.wholphin", "com.github.damontecres.wholphin.debug")
        val JELLYFIN_APP = listOf("org.jellyfin.androidtv", "org.jellyfin.androidtv.debug")
    }
}
