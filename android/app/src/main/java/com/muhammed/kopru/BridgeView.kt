package com.muhammed.kopru

import android.animation.ValueAnimator
import android.content.Context
import android.graphics.Canvas
import android.graphics.DashPathEffect
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PathMeasure
import android.graphics.drawable.Drawable
import android.util.AttributeSet
import android.view.View
import android.view.animation.LinearInterpolator
import androidx.core.content.ContextCompat
import com.google.android.material.color.MaterialColors
import kotlin.math.PI
import kotlin.math.sin

// Uygulamanın adı gibi: telefonla bilgisayar arasındaki köprü. Bağlanırken yayın üzerinde noktalar telefondan
// bilgisayara akar, bağlanılamayınca yay ortadan kopuk ve durgun görünür. Durum yazıyla da söylendiği için
// çizim süs sayılır, ekran okuyucuya okunmaz. Sistemde animasyonlar kapalıysa noktalar yerinde durur.
class BridgeView(context: Context, attrs: AttributeSet?) : View(context, attrs) {

    // IDLE: bağlanılmıyor (kesik çizgi, hareket yok). CONNECTED: dolu köprü.
    enum class State { CONNECTING, FAILED, IDLE, CONNECTED }

    var state = State.CONNECTING
        set(value) {
            field = value
            updateMotion()
            invalidate()
        }

    private val density = resources.displayMetrics.density
    private val radius = NODE_RADIUS_DP * density
    private val iconSize = (ICON_DP * density).toInt()
    private val phone: Drawable = ContextCompat.getDrawable(context, R.drawable.ic_phone)!!.mutate()
    private val computer: Drawable = ContextCompat.getDrawable(context, R.drawable.ic_computer)!!.mutate()

    private val nodePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = MaterialColors.getColor(this@BridgeView, com.google.android.material.R.attr.colorSecondaryContainer)
    }
    private val arcPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = ARC_WIDTH_DP * density
        strokeCap = Paint.Cap.ROUND
    }
    private val dotPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = MaterialColors.getColor(this@BridgeView, com.google.android.material.R.attr.colorPrimary)
    }
    private val waitingColor = MaterialColors.getColor(this, com.google.android.material.R.attr.colorOutlineVariant)
    private val brokenColor = MaterialColors.getColor(this, com.google.android.material.R.attr.colorOutline)
    private val dashes = DashPathEffect(floatArrayOf(DASH_DP * density, GAP_DP * density), 0f)

    private val arc = Path()
    private val piece = Path()
    private val measure = PathMeasure()
    private val point = FloatArray(2)
    private var phase = 0f

    private val motion = ValueAnimator.ofFloat(0f, 1f).apply {
        duration = TRAVEL_MS
        repeatCount = ValueAnimator.INFINITE
        interpolator = LinearInterpolator()
        addUpdateListener {
            phase = it.animatedValue as Float
            invalidate()
        }
    }

    init {
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO
        val tint = MaterialColors.getColor(this, com.google.android.material.R.attr.colorOnSecondaryContainer)
        phone.setTint(tint)
        computer.setTint(tint)
    }

    override fun onSizeChanged(width: Int, height: Int, oldWidth: Int, oldHeight: Int) {
        val y = height - radius
        val left = radius
        val right = width - radius
        arc.reset()
        arc.moveTo(left, y - radius)
        arc.quadTo(width / 2f, y - radius - height * ARC_RISE, right, y - radius)
        measure.setPath(arc, false)
        place(phone, left, y)
        place(computer, right, y)
    }

    private fun place(icon: Drawable, x: Float, y: Float) {
        val half = iconSize / 2
        icon.setBounds((x - half).toInt(), (y - half).toInt(), (x + half).toInt(), (y + half).toInt())
    }

    override fun onDraw(canvas: Canvas) {
        val length = measure.length
        when (state) {
            State.FAILED -> {
                // Kopuk köprü: renk değil, ortadaki boşluk anlatır.
                arcPaint.color = brokenColor
                arcPaint.pathEffect = null
                drawPiece(canvas, 0f, length * BREAK_START)
                drawPiece(canvas, length * BREAK_END, length)
            }
            State.CONNECTED -> {
                arcPaint.color = dotPaint.color
                arcPaint.alpha = 255
                arcPaint.pathEffect = null
                canvas.drawPath(arc, arcPaint)
            }
            State.IDLE -> {
                arcPaint.color = waitingColor
                arcPaint.pathEffect = dashes
                canvas.drawPath(arc, arcPaint)
            }
            State.CONNECTING -> {
                arcPaint.color = waitingColor
                arcPaint.pathEffect = dashes
                canvas.drawPath(arc, arcPaint)
                for (i in 0 until DOTS) {
                    val t = (phase + i.toFloat() / DOTS) % 1f
                    measure.getPosTan(length * t, point, null)
                    // Uçlarda solar: noktalar telefondan çıkıp bilgisayara girer gibi görünür.
                    dotPaint.alpha = (sin(t * PI) * 255).toInt()
                    canvas.drawCircle(point[0], point[1], DOT_DP * density, dotPaint)
                }
            }
        }

        val y = height - radius
        canvas.drawCircle(radius, y, radius, nodePaint)
        canvas.drawCircle(width - radius, y, radius, nodePaint)
        phone.draw(canvas)
        computer.draw(canvas)
    }

    private fun drawPiece(canvas: Canvas, from: Float, to: Float) {
        piece.reset()
        measure.getSegment(from, to, piece, true)
        canvas.drawPath(piece, arcPaint)
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        updateMotion()
    }

    override fun onDetachedFromWindow() {
        motion.cancel()
        super.onDetachedFromWindow()
    }

    override fun onVisibilityAggregated(isVisible: Boolean) {
        super.onVisibilityAggregated(isVisible)
        updateMotion()
    }

    private fun updateMotion() {
        val moving = state == State.CONNECTING && isAttachedToWindow && isShown && ValueAnimator.areAnimatorsEnabled()
        if (moving && !motion.isStarted) motion.start()
        if (!moving) motion.cancel()
    }

    private companion object {
        const val NODE_RADIUS_DP = 28f
        const val ICON_DP = 26
        const val ARC_WIDTH_DP = 3f
        const val DASH_DP = 2f
        const val GAP_DP = 7f
        const val DOT_DP = 4.5f
        const val DOTS = 3
        const val TRAVEL_MS = 1800L
        const val ARC_RISE = 0.45f
        const val BREAK_START = 0.42f
        const val BREAK_END = 0.58f
    }
}
