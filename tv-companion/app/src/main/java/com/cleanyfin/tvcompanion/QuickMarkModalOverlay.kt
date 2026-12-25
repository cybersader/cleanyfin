package com.cleanyfin.tvcompanion

import android.content.Context
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView

/**
 * Quiet, focusable D-pad Quick-Mark side sheet drawn with TYPE_ACCESSIBILITY_OVERLAY over
 * Jellyfin TV or Wholphin without leaving the playing activity.
 *
 * Matches the main app's crisp focus language: flat dark surface, hairline dividers, zero nested
 * boxes, and bright pure-white focused pills so the active choice is unmistakable from the couch.
 */
class QuickMarkModalOverlay(private val context: Context) {
    companion object {
        private const val IDLE_DISMISS_MS = 45_000L
        private const val QR_DISMISS_MS = 120_000L
    }

    data class Callbacks(
        val onMarkMoment: () -> Unit,
        val onToggleSpan: () -> Unit,
        val onCancelSpan: () -> Unit,
        val onTagCategory: (categoryId: String, categoryLabel: String) -> Unit,
        val onOpenPhoneQr: () -> Unit,
        val onDismissed: () -> Unit = {},
    )

    data class SpanDisplay(val startFormatted: String, val categoryLabel: String?)

    private data class ModalButton(
        val root: LinearLayout,
        val label: TextView,
        var recording: Boolean = false,
        var muted: Boolean = false,
    )

    private val mainHandler = Handler(Looper.getMainLooper())
    private val windowManager = context.getSystemService(Context.WINDOW_SERVICE) as WindowManager
    private var rootView: View? = null
    private var dismissRunnable: Runnable? = null
    private var currentCallbacks: Callbacks? = null

    private var statusText: TextView? = null
    private var spanButton: ModalButton? = null
    private var cancelSpanButton: ModalButton? = null
    private var qrPanel: LinearLayout? = null
    private var qrStatusText: TextView? = null
    private var qrImageView: ImageView? = null
    private var qrUrlText: TextView? = null
    private var qrShowing: Boolean = false

    val isShowing: Boolean
        get() = rootView != null

    fun show(
        phoneUrl: String,
        openSpan: SpanDisplay?,
        expandQrInitially: Boolean = false,
        callbacks: Callbacks,
    ) {
        mainHandler.post {
            removeNow(notify = false)
            currentCallbacks = callbacks
            qrShowing = false

            val density = context.resources.displayMetrics.density
            fun dp(v: Int): Int = (v * density).toInt()

            val container = object : FrameLayout(context) {
                override fun dispatchKeyEvent(event: KeyEvent): Boolean {
                    resetAutoDismiss()
                    if (event.keyCode == KeyEvent.KEYCODE_BACK) {
                        if (event.action == KeyEvent.ACTION_UP) {
                            dismiss()
                        }
                        return true
                    }
                    return super.dispatchKeyEvent(event)
                }
            }

            val sheetBg = GradientDrawable().apply {
                shape = GradientDrawable.RECTANGLE
                cornerRadius = dp(18).toFloat()
                setColor(Color.parseColor("#F0111114"))
                setStroke(dp(1), Color.parseColor("#2A2A30"))
            }

            val cardRow = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                background = sheetBg
                setPadding(dp(22), dp(20), dp(22), dp(20))
                elevation = dp(14).toFloat()
            }
            container.addView(cardRow)

            // Left column: Quick-Mark controls
            val actionsCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(dp(316), LinearLayout.LayoutParams.WRAP_CONTENT)
            }
            cardRow.addView(actionsCol)

            // Quiet brand header: Cleanyfin fin mark + "Quick-Mark"
            val headerRow = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                ).apply {
                    bottomMargin = dp(4)
                }
            }
            headerRow.addView(
                ImageView(context).apply {
                    setImageResource(R.drawable.ic_cleanyfin_mark)
                    layoutParams = LinearLayout.LayoutParams(dp(24), dp(24)).apply {
                        rightMargin = dp(10)
                    }
                },
            )
            headerRow.addView(
                TextView(context).apply {
                    text = "Quick-Mark"
                    setTextColor(Color.parseColor("#F5F5F7"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 18.5f)
                    setTypeface(typeface, Typeface.BOLD)
                },
            )
            actionsCol.addView(headerRow)

            val status = TextView(context).apply {
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
                setPadding(0, dp(2), 0, dp(14))
            }
            statusText = status
            actionsCol.addView(status)

            val markBtn = makeModalButton("Mark moment") {
                callbacks.onMarkMoment()
            }
            actionsCol.addView(markBtn.root)

            val spanBtn = makeModalButton("Start scene") {
                callbacks.onToggleSpan()
            }
            spanButton = spanBtn
            actionsCol.addView(spanBtn.root)

            val cancelBtn = makeModalButton("Cancel scene", muted = true) {
                callbacks.onCancelSpan()
            }.also {
                it.root.visibility = View.GONE
            }
            cancelSpanButton = cancelBtn
            actionsCol.addView(cancelBtn.root)

            actionsCol.addView(makeDivider())

            actionsCol.addView(
                TextView(context).apply {
                    text = "TAG MOMENT"
                    setTextColor(Color.parseColor("#7E7E87"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
                    setTypeface(typeface, Typeface.BOLD)
                    letterSpacing = 0.08f
                    setPadding(0, dp(2), 0, dp(8))
                },
            )

            actionsCol.addView(makeTagRow("language" to "Language", "violence" to "Violence", callbacks))
            actionsCol.addView(makeTagRow("sex_nudity" to "Sex / Nudity", "other" to "Other", callbacks))

            actionsCol.addView(makeDivider())

            val phoneBtn = makeModalButton("Open on phone (QR code)") {
                showQrPanel(phoneUrl, "Arming phone handoff...")
                callbacks.onOpenPhoneQr()
            }
            actionsCol.addView(phoneBtn.root)

            val closeBtn = makeModalButton("Close", muted = true) {
                dismiss()
            }.also {
                (it.root.layoutParams as LinearLayout.LayoutParams).bottomMargin = 0
            }
            actionsCol.addView(closeBtn.root)

            // Right column: flat, quiet Phone Remote QR area (separated by a hairline, no nested box border)
            val qrCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER_HORIZONTAL
                visibility = View.GONE
                layoutParams = LinearLayout.LayoutParams(dp(236), LinearLayout.LayoutParams.WRAP_CONTENT).apply {
                    leftMargin = dp(22)
                }
                setPadding(dp(4), dp(4), dp(4), dp(4))
            }
            qrPanel = qrCol
            cardRow.addView(qrCol)

            qrCol.addView(
                TextView(context).apply {
                    text = "Open on your phone"
                    setTextColor(Color.parseColor("#F5F5F7"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                    setTypeface(typeface, Typeface.BOLD)
                    setPadding(0, 0, 0, dp(10))
                },
            )

            val qrWhiteFrame = FrameLayout(context).apply {
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = dp(12).toFloat()
                    setColor(Color.WHITE)
                }
                setPadding(dp(10), dp(10), dp(10), dp(10))
                layoutParams = LinearLayout.LayoutParams(dp(206), dp(206))
            }
            val qrImg = ImageView(context).apply {
                layoutParams = FrameLayout.LayoutParams(
                    FrameLayout.LayoutParams.MATCH_PARENT,
                    FrameLayout.LayoutParams.MATCH_PARENT,
                )
                scaleType = ImageView.ScaleType.FIT_CENTER
                contentDescription = "QR code to open Cleanyfin on your phone"
            }
            qrImageView = qrImg
            qrWhiteFrame.addView(qrImg)
            qrCol.addView(qrWhiteFrame)

            val urlTv = TextView(context).apply {
                setTextColor(Color.parseColor("#D9B26A"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                setTypeface(Typeface.MONOSPACE)
                gravity = Gravity.CENTER
                setPadding(0, dp(10), 0, dp(6))
            }
            qrUrlText = urlTv
            qrCol.addView(urlTv)

            val qrStatus = TextView(context).apply {
                setTextColor(Color.parseColor("#9A9AA2"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
                gravity = Gravity.CENTER
            }
            qrStatusText = qrStatus
            qrCol.addView(qrStatus)

            allowFocusGrowth(container)
            applySpanState(openSpan)
            if (expandQrInitially) {
                showQrPanel(phoneUrl, "Arming phone handoff...")
            }

            val params = WindowManager.LayoutParams(
                WindowManager.LayoutParams.WRAP_CONTENT,
                WindowManager.LayoutParams.WRAP_CONTENT,
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                WindowManager.LayoutParams.FLAG_DIM_BEHIND or
                    WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
                PixelFormat.TRANSLUCENT,
            ).apply {
                gravity = Gravity.END or Gravity.CENTER_VERTICAL
                x = dp(36)
                dimAmount = 0.5f
            }

            try {
                windowManager.addView(container, params)
                rootView = container
                markBtn.root.requestFocus()
                resetAutoDismiss()
            } catch (_: Exception) {
                clearRefs()
            }
        }
    }

    fun updateSpanState(openSpan: SpanDisplay?) {
        mainHandler.post { applySpanState(openSpan) }
    }

    fun updateStatus(message: String, isError: Boolean = false) {
        mainHandler.post {
            val tv = statusText ?: return@post
            tv.text = message
            tv.setTextColor(Color.parseColor(if (isError) "#F0A399" else "#9A9AA2"))
        }
    }

    fun updateQrStatus(message: String, isError: Boolean = false) {
        mainHandler.post {
            val tv = qrStatusText ?: return@post
            tv.text = message
            tv.setTextColor(Color.parseColor(if (isError) "#F0A399" else "#E5E5EA"))
            resetAutoDismiss()
        }
    }

    fun dismiss() {
        mainHandler.post { removeNow(notify = true) }
    }

    private fun applySpanState(openSpan: SpanDisplay?) {
        val status = statusText ?: return
        val btn = spanButton ?: return
        val cancelBtn = cancelSpanButton ?: return
        if (openSpan != null) {
            val tagPart = if (!openSpan.categoryLabel.isNullOrBlank()) " (${openSpan.categoryLabel})" else ""
            status.text = "Scene open from ${openSpan.startFormatted}$tagPart"
            status.setTextColor(Color.parseColor("#F0A399"))
            btn.label.text = "Stop scene (${openSpan.startFormatted})"
            btn.recording = true
            btn.root.setBackgroundResource(R.drawable.btn_recording_bg)
            applyModalButtonVisual(btn, focused = btn.root.isFocused)
            cancelBtn.root.visibility = View.VISIBLE
        } else {
            status.text = "Back closes"
            status.setTextColor(Color.parseColor("#7E7E87"))
            btn.label.text = "Start scene"
            btn.recording = false
            btn.root.setBackgroundResource(R.drawable.btn_tv)
            applyModalButtonVisual(btn, focused = btn.root.isFocused)
            cancelBtn.root.visibility = View.GONE
        }
    }

    private fun showQrPanel(phoneUrl: String, initialStatus: String) {
        val panel = qrPanel ?: return
        val img = qrImageView ?: return
        val urlTv = qrUrlText ?: return
        val statusTv = qrStatusText ?: return

        val bitmap = QrEncoder.renderBitmap(phoneUrl, targetSizePx = 360, quietModules = 2)
        if (bitmap != null) {
            img.setImageBitmap(bitmap)
            img.visibility = View.VISIBLE
        } else {
            img.visibility = View.GONE
        }
        urlTv.text = phoneUrl
        statusTv.text = initialStatus
        statusTv.setTextColor(Color.parseColor("#9A9AA2"))
        panel.visibility = View.VISIBLE
        qrShowing = true
        resetAutoDismiss()
    }

    private fun makeDivider(): View {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        return View(context).apply {
            setBackgroundColor(Color.parseColor("#232329"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                dp(1),
            ).apply {
                topMargin = dp(4)
                bottomMargin = dp(10)
            }
        }
    }

    private fun makeModalButton(
        text: String,
        muted: Boolean = false,
        onClick: () -> Unit,
    ): ModalButton {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        val container = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.START or Gravity.CENTER_VERTICAL
            setBackgroundResource(R.drawable.btn_tv)
            setPadding(dp(16), dp(11), dp(16), dp(11))
            isFocusable = true
            isFocusableInTouchMode = false
            isClickable = true
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(8)
            }
        }
        val label = TextView(context).apply {
            this.text = text
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14.5f)
            setTypeface(typeface, Typeface.BOLD)
        }
        container.addView(label)

        val btn = ModalButton(container, label, recording = false, muted = muted)
        applyModalButtonVisual(btn, focused = false)

        container.setOnFocusChangeListener { v, hasFocus ->
            applyModalButtonVisual(btn, focused = hasFocus)
            val scale = if (hasFocus) 1.03f else 1.0f
            v.animate().scaleX(scale).scaleY(scale).setDuration(90L).start()
        }
        container.setOnClickListener {
            resetAutoDismiss()
            onClick()
        }
        return btn
    }

    private fun applyModalButtonVisual(btn: ModalButton, focused: Boolean) {
        val color = when {
            focused -> Color.parseColor("#101012")
            btn.recording -> Color.parseColor("#F8D4CE")
            btn.muted -> Color.parseColor("#9A9AA2")
            else -> Color.parseColor("#ECECF0")
        }
        btn.label.setTextColor(color)
    }

    private fun makeTagRow(
        left: Pair<String, String>,
        right: Pair<String, String>,
        callbacks: Callbacks,
    ): LinearLayout {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        val row = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(8)
            }
        }
        fun tagChip(pair: Pair<String, String>, rightMarginDp: Int): LinearLayout {
            val chip = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER
                setBackgroundResource(R.drawable.btn_tv)
                setPadding(dp(10), dp(10), dp(10), dp(10))
                isFocusable = true
                isFocusableInTouchMode = false
                isClickable = true
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                    rightMargin = dp(rightMarginDp)
                }
            }
            val label = TextView(context).apply {
                text = pair.second
                setTextColor(Color.parseColor("#E5E5EA"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
                setTypeface(typeface, Typeface.BOLD)
            }
            chip.addView(label)
            chip.setOnFocusChangeListener { v, hasFocus ->
                label.setTextColor(Color.parseColor(if (hasFocus) "#101012" else "#E5E5EA"))
                val scale = if (hasFocus) 1.03f else 1.0f
                v.animate().scaleX(scale).scaleY(scale).setDuration(90L).start()
            }
            chip.setOnClickListener {
                resetAutoDismiss()
                callbacks.onTagCategory(pair.first, pair.second)
            }
            return chip
        }
        row.addView(tagChip(left, 8))
        row.addView(tagChip(right, 0))
        return row
    }

    private fun resetAutoDismiss() {
        dismissRunnable?.let { mainHandler.removeCallbacks(it) }
        val timeout = if (qrShowing) QR_DISMISS_MS else IDLE_DISMISS_MS
        val runnable = Runnable { removeNow(notify = true) }
        dismissRunnable = runnable
        mainHandler.postDelayed(runnable, timeout)
    }

    private fun removeNow(notify: Boolean) {
        dismissRunnable?.let { mainHandler.removeCallbacks(it) }
        dismissRunnable = null
        val cb = currentCallbacks
        rootView?.let { view ->
            try {
                windowManager.removeViewImmediate(view)
            } catch (_: Exception) {
                // Already detached.
            }
        }
        clearRefs()
        if (notify) cb?.onDismissed()
    }

    private fun clearRefs() {
        rootView = null
        currentCallbacks = null
        statusText = null
        spanButton = null
        cancelSpanButton = null
        qrPanel = null
        qrStatusText = null
        qrImageView = null
        qrUrlText = null
        qrShowing = false
    }
}
