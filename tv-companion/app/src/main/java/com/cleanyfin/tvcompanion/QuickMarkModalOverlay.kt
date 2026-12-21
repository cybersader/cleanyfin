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
 * Visual system: Projection Room obsidian + warm brass primary focal point + clean 10-foot spacing.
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
                cornerRadius = dp(18).toFloat()
                setColor(Color.parseColor("#F5141210"))
                setStroke(dp(1), Color.parseColor("#3B3630"))
            }

            val cardRow = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                background = cardBg
                setPadding(dp(22), dp(20), dp(22), dp(20))
                elevation = dp(12).toFloat()
            }
            container.addView(cardRow)

            // Left column: brand lockup + primary D-pad actions
            val actionsCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(dp(332), LinearLayout.LayoutParams.WRAP_CONTENT)
            }
            cardRow.addView(actionsCol)

            // Brand header row with real Cleanyfin icon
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
            val logoBadge = FrameLayout(context).apply {
                layoutParams = LinearLayout.LayoutParams(dp(30), dp(30)).apply {
                    rightMargin = dp(10)
                }
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = dp(8).toFloat()
                    setColor(Color.parseColor("#2A2D31"))
                }
                setPadding(dp(5), dp(5), dp(5), dp(5))
                addView(
                    ImageView(context).apply {
                        setImageResource(R.drawable.ic_cleanyfin_mark)
                        layoutParams = FrameLayout.LayoutParams(
                            FrameLayout.LayoutParams.MATCH_PARENT,
                            FrameLayout.LayoutParams.MATCH_PARENT,
                        )
                    },
                )
            }
            headerRow.addView(logoBadge)
            headerRow.addView(
                TextView(context).apply {
                    text = "Cleanyfin"
                    setTextColor(Color.parseColor("#F5F2ED"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 19f)
                    setTypeface(typeface, Typeface.BOLD)
                },
            )
            headerRow.addView(
                TextView(context).apply {
                    text = "TV"
                    setTextColor(Color.parseColor("#141210"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 10.5f)
                    setTypeface(typeface, Typeface.BOLD)
                    background = GradientDrawable().apply {
                        shape = GradientDrawable.RECTANGLE
                        cornerRadius = dp(5).toFloat()
                        setColor(Color.parseColor("#D9B26A"))
                    }
                    setPadding(dp(6), dp(2), dp(6), dp(2))
                    layoutParams = LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.WRAP_CONTENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT,
                    ).apply {
                        leftMargin = dp(8)
                    }
                },
            )
            actionsCol.addView(headerRow)

            val status = TextView(context).apply {
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
                setPadding(0, dp(2), 0, dp(14))
            }
            statusText = status
            actionsCol.addView(status)

            // Primary focal action: warm brass filled button (hotkey -> OK = instant mark)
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
                setTextColor(Color.parseColor("#D4C9BC"))
                visibility = View.GONE
            }
            cancelSpanButton = cancelBtn
            actionsCol.addView(cancelBtn)

            // Hairline divider before Quick tags
            actionsCol.addView(makeDivider())

            val tagHeading = TextView(context).apply {
                text = "QUICK TAG"
                setTextColor(Color.parseColor("#9A9186"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
                setTypeface(typeface, Typeface.BOLD)
                letterSpacing = 0.08f
                setPadding(0, dp(2), 0, dp(8))
            }
            actionsCol.addView(tagHeading)

            val row1 = makeTagRow("language" to "Language", "violence" to "Violence", callbacks)
            val row2 = makeTagRow("sex_nudity" to "Sex / Nudity", "other" to "Other", callbacks)
            actionsCol.addView(row1)
            actionsCol.addView(row2)

            actionsCol.addView(makeDivider())

            val phoneBtn = makeActionButton("Open on Phone (QR)", primary = false) {
                showQrPanel(phoneUrl, "Arming phone handoff...")
                callbacks.onOpenPhoneQr()
            }
            actionsCol.addView(phoneBtn)

            val closeBtn = makeActionButton("Close (Back)", primary = false) {
                dismiss()
            }.apply {
                setTextColor(Color.parseColor("#A59C91"))
                setBackgroundResource(R.drawable.btn_chip_bg)
                (layoutParams as LinearLayout.LayoutParams).bottomMargin = 0
            }
            actionsCol.addView(closeBtn)

            // Right column: expandable couch-scannable QR panel
            val qrCol = LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER_HORIZONTAL
                visibility = View.GONE
                layoutParams = LinearLayout.LayoutParams(dp(248), LinearLayout.LayoutParams.WRAP_CONTENT).apply {
                    leftMargin = dp(20)
                }
                setPadding(dp(16), dp(16), dp(16), dp(16))
                background = GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    cornerRadius = dp(14).toFloat()
                    setColor(Color.parseColor("#1B1815"))
                    setStroke(dp(1), Color.parseColor("#35302A"))
                }
            }
            qrPanel = qrCol
            cardRow.addView(qrCol)

            qrCol.addView(
                TextView(context).apply {
                    text = "Scan on Phone"
                    setTextColor(Color.parseColor("#F5F2ED"))
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, 15.5f)
                    setTypeface(typeface, Typeface.BOLD)
                    setPadding(0, 0, 0, dp(10))
                },
            )

            // Crisp pure-white rounded frame around the QR code for effortless 10-foot camera lock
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
                setTextColor(Color.parseColor("#B7AEA4"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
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
                dimAmount = 0.48f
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
            btn.setBackgroundResource(R.drawable.btn_recording_bg)
            btn.setTextColor(Color.parseColor("#FBE3DF"))
            cancelBtn.visibility = View.VISIBLE
        } else {
            status.text = "Movie keeps playing — Back closes"
            status.setTextColor(Color.parseColor("#A59C91"))
            btn.text = "Start scene"
            btn.setBackgroundResource(R.drawable.btn_bg)
            btn.setTextColor(Color.parseColor("#ECE7DF"))
            cancelBtn.visibility = View.GONE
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
        statusTv.setTextColor(Color.parseColor("#B7AEA4"))
        panel.visibility = View.VISIBLE
        qrShowing = true
        resetAutoDismiss()
    }

    private fun makeDivider(): View {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        return View(context).apply {
            setBackgroundColor(Color.parseColor("#2A2622"))
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                dp(1),
            ).apply {
                topMargin = dp(4)
                bottomMargin = dp(10)
            }
        }
    }

    private fun makeActionButton(label: String, primary: Boolean, onClick: () -> Unit): Button {
        val density = context.resources.displayMetrics.density
        fun dp(v: Int): Int = (v * density).toInt()
        return Button(context).apply {
            text = label
            isAllCaps = false
            gravity = Gravity.START or Gravity.CENTER_VERTICAL
            setTextColor(Color.parseColor(if (primary) "#141210" else "#ECE7DF"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            if (primary) setTypeface(typeface, Typeface.BOLD)
            setBackgroundResource(if (primary) R.drawable.btn_active_bg else R.drawable.btn_bg)
            setPadding(dp(16), dp(11), dp(16), dp(11))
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
            setBackgroundResource(R.drawable.btn_chip_bg)
            setPadding(dp(10), dp(9), dp(10), dp(9))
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
