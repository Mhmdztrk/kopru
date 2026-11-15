package com.muhammed.kopru

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.View

// Renk tonu seçmek için gökkuşağı şerit.
class HueBar @JvmOverloads constructor(context: Context, attrs: AttributeSet? = null) : View(context, attrs) {

    var hue = 0f
        set(value) {
            field = value
            invalidate()
        }

    var onChange: ((Float) -> Unit)? = null
    var onRelease: (() -> Unit)? = null

    private val density = resources.displayMetrics.density
    private val bar = Paint(Paint.ANTI_ALIAS_FLAG)
    private val thumbFill = Paint(Paint.ANTI_ALIAS_FLAG)
    private val thumbEdge = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = THUMB_EDGE_DP * density
        color = Color.WHITE
    }

    override fun onSizeChanged(width: Int, height: Int, oldWidth: Int, oldHeight: Int) {
        val colors = IntArray(HUE_STOPS + 1) { Color.HSVToColor(floatArrayOf(it * MAX_HUE / HUE_STOPS, 1f, 1f)) }
        bar.shader = LinearGradient(inset(), 0f, width - inset(), 0f, colors, null, Shader.TileMode.CLAMP)
    }

    override fun onDraw(canvas: Canvas) {
        val middle = height / 2f
        val half = BAR_HEIGHT_DP * density / 2
        canvas.drawRoundRect(inset(), middle - half, width - inset(), middle + half, half, half, bar)

        val x = inset() + (width - 2 * inset()) * hue / MAX_HUE
        thumbFill.color = Color.HSVToColor(floatArrayOf(hue, 1f, 1f))
        canvas.drawCircle(x, middle, inset() - thumbEdge.strokeWidth, thumbFill)
        canvas.drawCircle(x, middle, inset() - thumbEdge.strokeWidth, thumbEdge)
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                parent?.requestDisallowInterceptTouchEvent(true)
                move(event.x)
            }
            MotionEvent.ACTION_MOVE -> move(event.x)
            MotionEvent.ACTION_UP -> {
                performClick()
                onRelease?.invoke()
            }
            MotionEvent.ACTION_CANCEL -> onRelease?.invoke()
        }
        return true
    }

    private fun move(x: Float) {
        hue = ((x - inset()) / (width - 2 * inset())).coerceIn(0f, 1f) * MAX_HUE
        onChange?.invoke(hue)
    }

    private fun inset() = THUMB_RADIUS_DP * density

    private companion object {
        const val MAX_HUE = 360f
        const val HUE_STOPS = 12
        const val BAR_HEIGHT_DP = 14
        const val THUMB_RADIUS_DP = 14
        const val THUMB_EDGE_DP = 3
    }
}
