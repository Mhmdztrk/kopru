package com.muhammed.kopru

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Matrix
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.widget.LinearLayout
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButtonToggleGroup
import com.google.android.material.color.MaterialColors
import java.io.IOException
import java.util.Locale
import kotlin.concurrent.thread

// Telefonu bilgisayarın çizim tableti yapar. İki mod var, seçim kayıtlı kalır:
// Kalem: basınca duyarlı kalem girişi; Paint gibi programlarda çizer. Çizim alanı ekranın oranındadır.
// Ekrana çiz: bilgisayar ekranı arkada canlı görünür, çizilen her şey bilgisayarda da ekranın üstünde saydam
// bir katmanda görünür; sunumda bir yerin altını çizmek için. Katman tıklamaları geçirir, sunum ilerlemeye devam eder.
// Bu moddan ya da ekrandan çıkınca bilgisayardaki çizim silinir.
class TabletActivity : AppCompatActivity(), ControlLink.Listener {

    private lateinit var pad: PenPad
    private lateinit var tools: View
    private lateinit var prefs: Prefs
    private var link: ControlLink? = null
    private var feed: ScreenFeed? = null
    private val swatches = mutableMapOf<Int, View>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_tablet)
        prefs = Prefs(this)
        pad = findViewById(R.id.tablet_pad)
        tools = findViewById(R.id.tablet_tools)
        pad.onPen = { state, x, y, pressure ->
            link?.send(String.format(Locale.ROOT, "!pen %s %.4f %.4f %.3f", state, x, y, pressure))
        }
        pad.onInk = { state, x, y ->
            link?.send(
                when (state) {
                    "up", "undo" -> "!ink $state"
                    else -> String.format(Locale.ROOT, "!ink %s %.4f %.4f", state, x, y)
                },
            )
        }
        val fit = findViewById<View>(R.id.tablet_fit)
        fit.setOnClickListener { pad.resetZoom() }
        pad.onZoomChanged = { zoomed -> fit.visibility = if (zoomed) View.VISIBLE else View.GONE }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        window.insetsController?.apply {
            hide(WindowInsets.Type.systemBars())
            systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }

        val colors = findViewById<LinearLayout>(R.id.tablet_colors)
        for (color in INK_COLORS) {
            val swatch = View(this).apply {
                layoutParams = LinearLayout.LayoutParams(dp(SWATCH_DP), dp(SWATCH_DP)).apply { marginEnd = dp(SWATCH_GAP_DP) }
                contentDescription = getString(R.string.tablet_color)
                setOnClickListener { chooseColor(color) }
            }
            swatches[color] = swatch
            colors.addView(swatch)
        }
        findViewById<View>(R.id.tablet_undo).setOnClickListener {
            pad.undo()
            link?.send("!ink undo")
        }
        findViewById<View>(R.id.tablet_clear).setOnClickListener {
            pad.clearInk()
            link?.send("!ink clear")
        }

        val modes = findViewById<MaterialButtonToggleGroup>(R.id.tablet_mode)
        modes.check(if (prefs.tabletOnScreen) R.id.tablet_mode_draw else R.id.tablet_mode_pen)
        modes.addOnButtonCheckedListener { _, id, checked ->
            if (checked) setOnScreen(id == R.id.tablet_mode_draw)
        }
        markColor()
    }

    override fun onStart() {
        super.onStart()
        link = ControlLink(this, this).also { it.start() }
        // Çizim alanı bilgisayarın ana ekranının oranında çizilir.
        link?.ask("cursor") { reply ->
            val width = reply.optInt("width")
            val height = reply.optInt("height")
            if (width > 0 && height > 0) pad.aspect = width.toFloat() / height
        }
        applyMode()
    }

    override fun onStop() {
        stopFeed()
        // Ekrandan çıkınca bilgisayardaki çizim kalmasın.
        link?.send("!ink clear")
        pad.clearInk()
        link?.stop()
        link = null
        super.onStop()
    }

    override fun onConnection(connected: Boolean, message: String?) {
        pad.message = if (connected) null else message
    }

    private fun setOnScreen(onScreen: Boolean) {
        if (onScreen == prefs.tabletOnScreen) return
        prefs.tabletOnScreen = onScreen
        if (!onScreen) {
            link?.send("!ink clear")
            pad.clearInk()
        }
        applyMode()
    }

    private fun applyMode() {
        val onScreen = prefs.tabletOnScreen
        pad.onScreen = onScreen
        tools.visibility = if (onScreen) View.VISIBLE else View.INVISIBLE
        if (onScreen) {
            link?.send("!ink color ${hex(prefs.inkColor)}")
            startFeed()
        } else {
            stopFeed()
            pad.frame = null
        }
    }

    private fun chooseColor(color: Int) {
        prefs.inkColor = color
        pad.inkColor = color
        link?.send("!ink color ${hex(color)}")
        markColor()
    }

    private fun markColor() {
        pad.inkColor = prefs.inkColor
        val edge = MaterialColors.getColor(pad, com.google.android.material.R.attr.colorOnSurface)
        for ((color, view) in swatches) {
            view.background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(color)
                setStroke(dp(if (color == prefs.inkColor) SELECTED_EDGE_DP else 1), edge)
            }
        }
    }

    // Arka plandaki canlı ekran, "Ekranı gör" ile aynı akış. Bluetooth'ta çalışmaz.
    private fun startFeed() {
        if (feed != null) return
        feed = ScreenFeed(this, object : ScreenFeed.Listener {
            override fun onScreenStatus(text: String) {
                pad.message = text
            }

            override fun onScreenCanvas(bitmap: Bitmap) {
                pad.frame = bitmap
            }

            override fun onScreenUpdated() {
                pad.invalidate()
            }
        }).also { it.start() }
    }

    private fun stopFeed() {
        feed?.stop()
        feed = null
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private companion object {
        const val SWATCH_DP = 30
        const val SWATCH_GAP_DP = 8
        const val SELECTED_EDGE_DP = 3

        val INK_COLORS = listOf(
            Color.rgb(0xFF, 0x2D, 0x2D),
            Color.rgb(0xFF, 0xD6, 0x00),
            Color.rgb(0x22, 0xC5, 0x5E),
            Color.rgb(0x2D, 0x8C, 0xFF),
            Color.WHITE,
        )

        fun hex(color: Int) = String.format(Locale.ROOT, "%06X", color and 0xFFFFFF)
    }
}

class PenPad(context: Context, attrs: AttributeSet?) : View(context, attrs) {
    var onPen: ((String, Float, Float, Float) -> Unit)? = null
    var onInk: ((String, Float, Float) -> Unit)? = null

    // Yakınlaştırma değişti: "Sığdır" düğmesi sadece yakınlaştırılmışken görünür.
    var onZoomChanged: ((Boolean) -> Unit)? = null

    var aspect = DEFAULT_ASPECT
        set(value) {
            field = value
            layoutArea()
            invalidate()
        }

    var message: String? = null
        set(value) {
            field = value
            invalidate()
        }

    // Ekrana çiz modu: arkada bilgisayar ekranı, çizilenler kalır ve bilgisayara da gider.
    var onScreen = false
        set(value) {
            field = value
            stroke.reset()
            invalidate()
        }

    var frame: Bitmap? = null
        set(value) {
            field = value
            invalidate()
        }

    var inkColor = Color.RED

    private class Mark(val path: Path, val color: Int)

    private val density = resources.displayMetrics.density
    private val area = RectF()
    private val stroke = Path()
    private val marks = mutableListOf<Mark>()
    private var penX = -1f
    private var penY = -1f
    private var touching = false

    // İki parmakla yakınlaştırma: çizim alanının görünen kısmı. Çizgiler yakınlaştırılmamış koordinatlarda tutulur,
    // bilgisayara giden konum da ona göre hesaplanır; yakınlaşınca ekranın küçük bir yerine hassas çizilir.
    private val zoom = Matrix()
    private val inverse = Matrix()
    private val point = FloatArray(2)
    private val values = FloatArray(9)
    private val mapped = RectF()
    private var gesture = false
    private var lastFocusX = 0f
    private var lastFocusY = 0f
    private val scaler = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(detector: ScaleGestureDetector): Boolean {
            zoom.postScale(detector.scaleFactor, detector.scaleFactor, detector.focusX, detector.focusY)
            settleZoom()
            return true
        }
    })

    private val background = MaterialColors.getColor(this, com.google.android.material.R.attr.colorSurface)
    private val areaPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = MaterialColors.getColor(this@PenPad, com.google.android.material.R.attr.colorSurfaceContainer)
    }
    private val framePaint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val edgePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = density
        color = MaterialColors.getColor(this@PenPad, com.google.android.material.R.attr.colorOutlineVariant)
    }
    private val inkPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = INK_DP * density
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
    }
    private val penInk = MaterialColors.getColor(this, com.google.android.material.R.attr.colorPrimary)
    private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        textSize = TEXT_SP * resources.displayMetrics.scaledDensity
        textAlign = Paint.Align.CENTER
        color = MaterialColors.getColor(this@PenPad, com.google.android.material.R.attr.colorOnSurfaceVariant)
    }

    init {
        contentDescription = context.getString(R.string.tablet_title)
    }

    fun undo() {
        if (marks.isNotEmpty()) marks.removeAt(marks.size - 1)
        invalidate()
    }

    fun clearInk() {
        marks.clear()
        stroke.reset()
        invalidate()
    }

    fun resetZoom() {
        zoom.reset()
        settleZoom()
    }

    private fun scale(): Float {
        zoom.getValues(values)
        return values[Matrix.MSCALE_X]
    }

    // Yakınlaştırma 1 ile MAX_ZOOM arasında kalır ve çizim alanının dışındaki boşluk görünmez.
    private fun settleZoom() {
        val scale = scale()
        if (scale < 1f) zoom.postScale(1f / scale, 1f / scale, area.centerX(), area.centerY())
        if (scale > MAX_ZOOM) zoom.postScale(MAX_ZOOM / scale, MAX_ZOOM / scale, area.centerX(), area.centerY())
        mapped.set(area)
        zoom.mapRect(mapped)
        var dx = 0f
        var dy = 0f
        if (mapped.left > area.left) dx = area.left - mapped.left
        if (mapped.right < area.right) dx = area.right - mapped.right
        if (mapped.top > area.top) dy = area.top - mapped.top
        if (mapped.bottom < area.bottom) dy = area.bottom - mapped.bottom
        zoom.postTranslate(dx, dy)
        zoom.invert(inverse)
        onZoomChanged?.invoke(scale() > ZOOMED)
        invalidate()
    }

    override fun onSizeChanged(width: Int, height: Int, oldWidth: Int, oldHeight: Int) = layoutArea()

    private fun layoutArea() {
        val margin = MARGIN_DP * density
        val availableWidth = width - 2 * margin
        val availableHeight = height - 2 * margin - TEXT_SP * resources.displayMetrics.scaledDensity
        if (availableWidth <= 0 || availableHeight <= 0) return
        val fitWidth = minOf(availableWidth, availableHeight * aspect)
        val fitHeight = fitWidth / aspect
        val left = (width - fitWidth) / 2
        val top = margin
        area.set(left, top, left + fitWidth, top + fitHeight)
        resetZoom()
    }

    override fun onDraw(canvas: Canvas) {
        canvas.drawColor(background)
        val corner = CORNER_DP * density
        canvas.save()
        canvas.clipRect(area)
        canvas.concat(zoom)
        val shot = frame
        if (onScreen && shot != null) {
            canvas.drawBitmap(shot, null, area, framePaint)
        } else {
            canvas.drawRect(area, areaPaint)
        }
        if (onScreen) {
            for (mark in marks) {
                inkPaint.color = mark.color
                canvas.drawPath(mark.path, inkPaint)
            }
        } else {
            inkPaint.color = penInk
            canvas.drawPath(stroke, inkPaint)
            if (penX >= 0 && !touching) canvas.drawCircle(penX, penY, HOVER_DP * density, edgePaint)
        }
        canvas.restore()
        canvas.drawRoundRect(area, corner, corner, edgePaint)

        val hint = if (onScreen) R.string.tablet_draw_hint else R.string.tablet_hint
        val text = message ?: context.getString(hint)
        canvas.drawText(text, width / 2f, area.bottom + (MARGIN_DP * density + textPaint.textSize) / 2, textPaint)
    }

    // Ekrandaki dokunma noktası, yakınlaştırılmamış çizim koordinatına çevrilir.
    private fun unzoom(x: Float, y: Float): Pair<Float, Float> {
        point[0] = x
        point[1] = y
        inverse.mapPoints(point)
        return point[0] to point[1]
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (handleZoomGesture(event)) return true
        if (onScreen) return onScreenTouch(event)

        val stylus = event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS
        fun pressure(index: Int, historical: Int = -1): Float {
            if (!stylus) return FINGER_PRESSURE
            return if (historical >= 0) event.getHistoricalPressure(index, historical) else event.getPressure(index)
        }

        val (x, y) = unzoom(event.x, event.y)
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                touching = true
                stroke.reset()
                stroke.moveTo(x, y)
                send("down", x, y, pressure(0))
            }
            MotionEvent.ACTION_MOVE -> {
                for (h in 0 until event.historySize) {
                    val (hx, hy) = unzoom(event.getHistoricalX(0, h), event.getHistoricalY(0, h))
                    stroke.lineTo(hx, hy)
                    send("move", hx, hy, pressure(0, h))
                }
                stroke.lineTo(x, y)
                send("move", x, y, pressure(0))
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                touching = false
                send("up", x, y, 0f)
                if (!stylus) send("leave", x, y, 0f)
            }
        }
        penX = x
        penY = y
        invalidate()
        return true
    }

    // İki parmak çizmez, yakınlaştırır ve kaydırır. İkinci parmak değince ilk parmağın başlattığı çizgi
    // istemeden çizilmiş sayılır ve geri alınır. Parmakların hepsi kalkana kadar çizim yeniden başlamaz.
    private fun handleZoomGesture(event: MotionEvent): Boolean {
        scaler.onTouchEvent(event)
        when (event.actionMasked) {
            MotionEvent.ACTION_POINTER_DOWN -> {
                if (!gesture) abandonStroke()
                gesture = true
                lastFocusX = focusX(event, -1)
                lastFocusY = focusY(event, -1)
            }
            MotionEvent.ACTION_MOVE -> if (gesture && event.pointerCount >= 2) {
                val fx = focusX(event, -1)
                val fy = focusY(event, -1)
                zoom.postTranslate(fx - lastFocusX, fy - lastFocusY)
                lastFocusX = fx
                lastFocusY = fy
                settleZoom()
            }
            // Kalan parmakların ortası yeni çıkış noktasıdır, görüntü sıçramaz.
            MotionEvent.ACTION_POINTER_UP -> {
                lastFocusX = focusX(event, event.actionIndex)
                lastFocusY = focusY(event, event.actionIndex)
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> if (gesture) {
                gesture = false
                return true
            }
        }
        return gesture
    }

    // Parmakların ortası; "skip" sırasındaki kalkan parmak hesaba katılmaz.
    private fun focusX(event: MotionEvent, skip: Int): Float {
        val fingers = (0 until event.pointerCount).filter { it != skip }
        return fingers.map { event.getX(it) }.average().toFloat()
    }

    private fun focusY(event: MotionEvent, skip: Int): Float {
        val fingers = (0 until event.pointerCount).filter { it != skip }
        return fingers.map { event.getY(it) }.average().toFloat()
    }

    private fun abandonStroke() {
        if (onScreen) {
            if (marks.isNotEmpty()) {
                marks.removeAt(marks.size - 1)
                onInk?.invoke("up", 0f, 0f)
                onInk?.invoke("undo", 0f, 0f)
            }
        } else if (touching) {
            touching = false
            stroke.reset()
            send("up", penX, penY, 0f)
            send("leave", penX, penY, 0f)
        }
        invalidate()
    }

    // Ekrana çiz: her çizgi telefonda kalır ve aynı anda bilgisayardaki katmana gider.
    private fun onScreenTouch(event: MotionEvent): Boolean {
        val (x, y) = unzoom(event.x, event.y)
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                val path = Path().apply { moveTo(x, y) }
                marks += Mark(path, inkColor)
                ink("down", x, y)
            }
            MotionEvent.ACTION_MOVE -> {
                val path = marks.lastOrNull()?.path ?: return true
                for (h in 0 until event.historySize) {
                    val (hx, hy) = unzoom(event.getHistoricalX(0, h), event.getHistoricalY(0, h))
                    path.lineTo(hx, hy)
                    ink("move", hx, hy)
                }
                path.lineTo(x, y)
                ink("move", x, y)
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> ink("up", x, y)
        }
        invalidate()
        return true
    }

    // Kalem ekrana değmeden yaklaşınca imleç gezer, uzaklaşınca bırakılır.
    override fun onHoverEvent(event: MotionEvent): Boolean {
        if (onScreen || event.getToolType(0) != MotionEvent.TOOL_TYPE_STYLUS) return super.onHoverEvent(event)
        val (x, y) = unzoom(event.x, event.y)
        when (event.actionMasked) {
            MotionEvent.ACTION_HOVER_ENTER, MotionEvent.ACTION_HOVER_MOVE -> send("hover", x, y, 0f)
            MotionEvent.ACTION_HOVER_EXIT -> send("leave", x, y, 0f)
        }
        penX = if (event.actionMasked == MotionEvent.ACTION_HOVER_EXIT) -1f else x
        penY = y
        invalidate()
        return true
    }

    private fun normalized(x: Float, y: Float): Pair<Float, Float> =
        ((x - area.left) / area.width()).coerceIn(0f, 1f) to ((y - area.top) / area.height()).coerceIn(0f, 1f)

    private fun send(state: String, x: Float, y: Float, pressure: Float) {
        if (area.width() <= 0) return
        val (nx, ny) = normalized(x, y)
        onPen?.invoke(state, nx, ny, pressure.coerceIn(0f, 1f))
    }

    private fun ink(state: String, x: Float, y: Float) {
        if (area.width() <= 0) return
        val (nx, ny) = normalized(x, y)
        onInk?.invoke(state, nx, ny)
    }

    private companion object {
        const val DEFAULT_ASPECT = 16f / 9f
        const val MARGIN_DP = 16
        const val CORNER_DP = 12
        const val INK_DP = 3f
        const val HOVER_DP = 6f
        const val TEXT_SP = 14
        const val FINGER_PRESSURE = 0.5f
        const val MAX_ZOOM = 6f
        const val ZOOMED = 1.01f
    }
}
