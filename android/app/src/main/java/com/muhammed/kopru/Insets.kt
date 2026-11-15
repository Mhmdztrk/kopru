package com.muhammed.kopru

import android.os.Build
import android.view.View
import android.view.WindowInsets

// Android 15 ve sonrasında sayfa sistem çubuklarının altına uzanıyor.
fun applySystemBarInsets(root: View, includeBottom: Boolean = true) {
    if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return
    val left = root.paddingLeft
    val top = root.paddingTop
    val right = root.paddingRight
    val bottom = root.paddingBottom
    root.setOnApplyWindowInsetsListener { view, insets ->
        val bars = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.ime())
        view.setPadding(
            left + bars.left,
            top + bars.top,
            right + bars.right,
            bottom + if (includeBottom) bars.bottom else 0,
        )
        insets
    }
}
