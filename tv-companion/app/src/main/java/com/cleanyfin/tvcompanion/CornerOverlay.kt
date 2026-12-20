package com.cleanyfin.tvcompanion

import android.content.Context
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.drawable.GradientDrawable
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.WindowManager
import android.widget.TextView

/**
 * Discreet upper-right corner pill shown ONLY after server acknowledgement.
 * Uses TYPE_ACCESSIBILITY_OVERLAY with FLAG_NOT_FOCUSABLE | FLAG_NOT_TOUCHABLE
 * so it never pauses Wholphin, steals D-pad focus, or requires SYSTEM_ALERT_WINDOW.
 */
class CornerOverlay(private val context: Context) {
    companion object {
        const val DEFAULT_DURATION_MS = 1_500L
        const val HANDOFF_DURATION_MS = 2_200L
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val windowManager = context.getSystemService(Context.WINDOW_SERVICE) as WindowManager
    private var currentView: TextView? = null
    private var dismissRunnable: Runnable? = null

    fun show(message: String, isError: Boolean = false, durationMs: Long = DEFAULT_DURATION_MS) {
        mainHandler.post {
            removeNow()
            val density = context.resources.displayMetrics.density
            fun dp(v: Int): Int = (v * density).toInt()

            val bg = GradientDrawable().apply {
                shape = GradientDrawable.RECTANGLE
                cornerRadius = dp(10).toFloat()
                setColor(Color.parseColor("#EB191715"))
                val strokeColor = if (isError) Color.parseColor("#D96B52") else Color.parseColor("#C9A461")
                setStroke(dp(1), strokeColor)
            }

            val tv = TextView(context).apply {
                text = message
                setTextColor(Color.parseColor("#F3EFEA"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
                background = bg
                setPadding(dp(16), dp(10), dp(16), dp(10))
                elevation = dp(4).toFloat()
            }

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
                x = dp(28)
                y = dp(24)
            }

            try {
                windowManager.addView(tv, params)
                currentView = tv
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
