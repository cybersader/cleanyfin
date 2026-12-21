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
import android.view.View
import android.view.WindowManager
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView

/**
 * Discreet upper-right corner pill shown ONLY after server acknowledgement.
 * Uses TYPE_ACCESSIBILITY_OVERLAY with FLAG_NOT_FOCUSABLE | FLAG_NOT_TOUCHABLE
 * so it never pauses playback, steals D-pad focus, or requires SYSTEM_ALERT_WINDOW.
 */
class CornerOverlay(private val context: Context) {
    companion object {
        const val DEFAULT_DURATION_MS = 1_800L
        const val HANDOFF_DURATION_MS = 2_400L
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val windowManager = context.getSystemService(Context.WINDOW_SERVICE) as WindowManager
    private var currentView: View? = null
    private var dismissRunnable: Runnable? = null

    fun show(message: String, isError: Boolean = false, durationMs: Long = DEFAULT_DURATION_MS) {
        mainHandler.post {
            removeNow()
            val density = context.resources.displayMetrics.density
            fun dp(v: Int): Int = (v * density).toInt()

            val bg = GradientDrawable().apply {
                shape = GradientDrawable.RECTANGLE
                cornerRadius = dp(14).toFloat()
                setColor(Color.parseColor("#F0141210"))
                val strokeColor = if (isError) Color.parseColor("#D97264") else Color.parseColor("#D9B26A")
                setStroke(dp(1), strokeColor)
            }

            val pill = LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                background = bg
                setPadding(dp(14), dp(10), dp(16), dp(10))
                elevation = dp(8).toFloat()
            }

            val icon = ImageView(context).apply {
                setImageResource(R.drawable.ic_cleanyfin_mark)
                setColorFilter(Color.parseColor(if (isError) "#F0B5AB" else "#D9B26A"))
                layoutParams = LinearLayout.LayoutParams(dp(20), dp(20)).apply {
                    rightMargin = dp(10)
                }
            }
            pill.addView(icon)

            val tv = TextView(context).apply {
                text = message
                setTextColor(Color.parseColor(if (isError) "#F6CEC8" else "#F5F2ED"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
                setTypeface(typeface, Typeface.BOLD)
            }
            pill.addView(tv)

            val params = WindowManager.LayoutParams(
                WindowManager.LayoutParams.WRAP_CONTENT,
                WindowManager.LayoutParams.WRAP_CONTENT,
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
                    WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
                    WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or
                    WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
                PixelFormat.TRANSLUCENT,
            ).apply {
                gravity = Gravity.TOP or Gravity.END
                x = dp(32)
                y = dp(28)
            }

            try {
                windowManager.addView(pill, params)
                currentView = pill
                val runnable = Runnable { removeNow() }
                dismissRunnable = runnable
                mainHandler.postDelayed(runnable, durationMs)
            } catch (_: Exception) {
                currentView = null
            }
        }
    }

    fun dismiss() {
        mainHandler.post { removeNow() }
    }

    private fun removeNow() {
        dismissRunnable?.let { mainHandler.removeCallbacks(it) }
        dismissRunnable = null
        currentView?.let { view ->
            try {
                windowManager.removeViewImmediate(view)
            } catch (_: Exception) {
                // View already detached.
            }
        }
        currentView = null
    }
}
