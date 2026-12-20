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
import android.widget.Button
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView

/**
 * Focusable D-pad quick-mark side modal drawn with TYPE_ACCESSIBILITY_OVERLAY directly over
 * Jellyfin TV or Wholphin without leaving the playing activity or requiring extra permissions.
 *
 * Actions:
 * - Mark moment (default focus: hotkey + OK = instant mark)
 * - Start scene / Stop scene (plus Cancel scene when open)
 * - Quick category tags (Language, Violence, Sex / Nudity, Other)
 * - Open on Phone (QR): arms the 3-minute phone handoff and shows a couch-scannable QR code
 *   pointing to `<serverUrl>/cleanyfin`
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

    private val mainHandler = Handler(Looper.getMainLooper())
    private val windowManager = context.getSystemService(Context.WINDOW_SERVICE) as WindowManager
    private var rootView: View? = null
    private var dismissRunnable: Runnable? = null
    private var currentCallbacks: Callbacks? = null

    private var statusText: TextView? = null
    private var spanButton: Button? = null
    private var cancelSpanButton: Button? = null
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

            val cardBg = GradientDrawable().apply {
                shape = GradientDrawable.RECTANGLE
                cornerRadius = dp(16).toFloat()
                setColor(Color.parseColor("#F5141210"))
                setStroke(dp(1), Color.parseColor("#3E3832"))
            }

            val cardRow = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                background = cardBg
                setPadding(dp(20), dp(18), dp(20), dp(18))
                elevation = dp(10).toFloat()
            }
            container.addView(cardRow)

            // Left column: primary D-pad actions
            val actionsCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(dp(320), LinearLayout.LayoutParams.WRAP_CONTENT)
            }
            cardRow.addView(actionsCol)

            val title = TextView(context).apply {
                text = "Cleanyfin"
                setTextColor(Color.parseColor("#E3B76B"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 19f)
                setTypeface(typeface, Typeface.BOLD)
            }
            actionsCol.addView(title)

            val status = TextView(context).apply {
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
                setPadding(0, dp(2), 0, dp(12))
            }
            statusText = status
            actionsCol.addView(status)

            val markBtn = makeActionButton("Mark moment", primary = true) {
                callbacks.onMarkMoment()
            }
            actionsCol.addView(markBtn)

            val spanBtn = makeActionButton("Start scene", primary = false) {
                callbacks.onToggleSpan()
            }
            spanButton = spanBtn
            actionsCol.addView(spanBtn)

            val cancelBtn = makeActionButton("Cancel open scene", primary = false) {
                callbacks.onCancelSpan()
            }.apply {
                visibility = View.GONE
            }
            cancelSpanButton = cancelBtn
            actionsCol.addView(cancelBtn)

            // Quick category tags (2x2 D-pad grid)
            val tagHeading = TextView(context).apply {
                text = "Quick tag"
                setTextColor(Color.parseColor("#9E958A"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                setPadding(0, dp(6), 0, dp(6))
            }
            actionsCol.addView(tagHeading)

            val row1 = makeTagRow(
                "language" to "Language",
                "violence" to "Violence",
                callbacks,
            )
            val row2 = makeTagRow(
                "sex_nudity" to "Sex / Nudity",
                "other" to "Other",
                callbacks,
            )
            actionsCol.addView(row1)
            actionsCol.addView(row2)

            val phoneBtn = makeActionButton("Open on Phone (QR)", primary = false) {
                showQrPanel(phoneUrl, "Arming phone handoff...")
                callbacks.onOpenPhoneQr()
            }.apply {
                (layoutParams as LinearLayout.LayoutParams).topMargin = dp(6)
            }
            actionsCol.addView(phoneBtn)

            val closeBtn = makeActionButton("Close (Back)", primary = false) {
                dismiss()
            }.apply {
                setTextColor(Color.parseColor("#B7AEA4"))
            }
            actionsCol.addView(closeBtn)

            // Right column: expandable couch-scannable QR panel
            val qrCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER_HORIZONTAL
                visibility = View.GONE
                layoutParams = LinearLayout.LayoutParams(dp(236), LinearLayout.LayoutParams.WRAP_CONTENT).apply {
                    leftMargin = dp(20)
                }
                setPadding(dp(16), dp(10), dp(16), dp(10))
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = dp(12).toFloat()
                    setColor(Color.parseColor("#1D1A17"))
                    setStroke(dp(1), Color.parseColor("#35302A"))
                }
            }
            qrPanel = qrCol
            cardRow.addView(qrCol)

            qrCol.addView(TextView(context).apply {
                text = "Open on Phone"
                setTextColor(Color.parseColor("#F3EFEA"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
                setTypeface(typeface, Typeface.BOLD)
                setPadding(0, 0, 0, dp(8))
            })

            val qrImg = ImageView(context).apply {
                layoutParams = LinearLayout.LayoutParams(dp(188), dp(188))
                scaleType = ImageView.ScaleType.FIT_CENTER
                contentDescription = "QR code to open Cleanyfin on your phone"
            }
            qrImageView = qrImg
            qrCol.addView(qrImg)

            val urlTv = TextView(context).apply {
                setTextColor(Color.parseColor("#E3B76B"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                setTypeface(Typeface.MONOSPACE)
                gravity = Gravity.CENTER
                setPadding(0, dp(8), 0, dp(4))
            }
            qrUrlText = urlTv
            qrCol.addView(urlTv)

            val qrStatus = TextView(context).apply {
                setTextColor(Color.parseColor("#B7AEA4"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                gravity = Gravity.CENTER
            }
            qrStatusText = qrStatus
            qrCol.addView(qrStatus)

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
                dimAmount = 0.45f
            }

            try {
                windowManager.addView(container, params)
                rootView = container
                markBtn.requestFocus()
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
            tv.setTextColor(Color.parseColor(if (isError) "#F0B5AB" else "#A7D19B"))
        }
    }

    fun updateQrStatus(message: String, isError: Boolean = false) {
        mainHandler.post {
            val tv = qrStatusText ?: return@post
            tv.text = message
            tv.setTextColor(Color.parseColor(if (isError) "#F0B5AB" else "#A7D19B"))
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
            status.text = "Recording scene from ${openSpan.startFormatted}$tagPart"
            status.setTextColor(Color.parseColor("#F0B5AB"))
            btn.text = "Stop scene (from ${openSpan.startFormatted})"
            cancelBtn.visibility = View.VISIBLE
        } else {
            status.text = "Pick an action, or press Back to keep watching"
            status.setTextColor(Color.parseColor("#B7AEA4"))
            btn.text = "Start scene"
            cancelBtn.visibility = View.GONE
        }
    }

    private fun showQrPanel(phoneUrl: String, initialStatus: String) {
        val panel = qrPanel ?: return
        val img = qrImageView ?: return
        val urlTv = qrUrlText ?: return
        val statusTv = qrStatusText ?: return

        val bitmap = QrEncoder.renderBitmap(phoneUrl, targetSizePx = 360)
        if (bitmap != null) {
            img.setImageBitmap(bitmap)
            img.visibility = View.VISIBLE
        } else {
            img.visibility = View.GONE
        }
        urlTv.text = phoneUrl
        statusTv.text = initialStatus
        statusTv.setTextColor(Color.parseColor("#B7AEA4"))
        panel.visibility = View.VISIBLE
        qrShowing = true
        resetAutoDismiss()
    }

    private fun makeActionButton(label: String, primary: Boolean, onClick: () -> Unit): Button {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        return Button(context).apply {
            text = label
            isAllCaps = false
            gravity = Gravity.START or Gravity.CENTER_VERTICAL
            setTextColor(Color.parseColor(if (primary) "#F3EFEA" else "#E5DFD7"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            if (primary) setTypeface(typeface, Typeface.BOLD)
            setBackgroundResource(R.drawable.btn_bg)
            setPadding(dp(16), dp(10), dp(16), dp(10))
            isFocusable = true
            isFocusableInTouchMode = false
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT,
            ).apply {
                bottomMargin = dp(8)
            }
            setOnClickListener {
                resetAutoDismiss()
                onClick()
            }
        }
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
        fun tagButton(pair: Pair<String, String>, rightMarginDp: Int): Button = Button(context).apply {
            text = pair.second
            isAllCaps = false
            setTextColor(Color.parseColor("#E5DFD7"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13.5f)
            setBackgroundResource(R.drawable.btn_bg)
            setPadding(dp(10), dp(8), dp(10), dp(8))
            isFocusable = true
            isFocusableInTouchMode = false
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                rightMargin = dp(rightMarginDp)
            }
            setOnClickListener {
                resetAutoDismiss()
                callbacks.onTagCategory(pair.first, pair.second)
            }
        }
        row.addView(tagButton(left, 8))
        row.addView(tagButton(right, 0))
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
