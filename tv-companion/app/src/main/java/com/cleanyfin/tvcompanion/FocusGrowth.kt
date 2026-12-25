package com.cleanyfin.tvcompanion

import android.view.View
import android.view.ViewGroup

/**
 * Focused buttons grow slightly past their own row. Android trims children to each parent's
 * bounds by default, which cut off the rounded left and right edges, so every container between
 * the button and the padded screen edge has to allow drawing outside itself.
 */
internal fun allowFocusGrowth(view: View) {
    if (view !is ViewGroup) return
    view.clipChildren = false
    view.clipToPadding = false
    for (i in 0 until view.childCount) allowFocusGrowth(view.getChildAt(i))
}
