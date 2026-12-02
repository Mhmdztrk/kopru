package com.muhammed.kopru.tv

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Intent
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Point
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.widget.ImageView
import android.widget.TextView

// Telefondan fare gibi yönetme. Android ekrana dokunmayı sadece erişilebilirlik hizmetine izin veriyor; kullanıcı
// televizyonun Erişilebilirlik ayarından bir kez açar. Televizyonda bir imleç gezer, tıklama o noktaya dokunma olur.
// Ekrandaki içeriği okumaz. Komutlar telefondan TPTR bağlantısıyla gelir (bkz. TvService, TASARIM.md).
// Biri televizyonu yönetirken ya da izlerken köşede bunu söyleyen küçük bir yazı da gösterir.
class PointerService : AccessibilityService() {

    private val main = Handler(Looper.getMainLooper())
    private val hide = Runnable { hideCursor() }
    private var cursor: ImageView? = null
    private var useLabel: TextView? = null
    private var x = 0f
    private var y = 0f

    override fun onServiceConnected() {
        active = this
        TvState.changed()
    }

    override fun onUnbind(intent: Intent?): Boolean {
        stop()
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        stop()
        super.onDestroy()
    }

    private fun stop() {
        main.removeCallbacks(hide)
        hideCursor()
        showUseLabel(null)
        if (active === this) active = null
        TvState.changed()
    }

    // Köşedeki küçük yazı: kimin bu televizyonu yönettiği ya da izlediği (bkz. TvService.showUse). Dokunmayı ve
    // kumandayı engellemez. text null ise kalkar.
    private fun showUseLabel(text: String?) {
        val manager = getSystemService(WindowManager::class.java)
        if (text == null) {
            useLabel?.let { manager.removeView(it) }
            useLabel = null
            return
        }
        val label = useLabel ?: TextView(this).also { view ->
            val density = resources.displayMetrics.density
            view.textSize = USE_TEXT_SP
            view.setTextColor(getColor(R.color.on_surface))
            view.background = GradientDrawable().apply {
                setColor(getColor(R.color.surface_container_high))
                cornerRadius = USE_CORNER_DP * density
            }
            view.alpha = USE_ALPHA
            val padding = (USE_PADDING_DP * density).toInt()
            view.setPadding(padding * 2, padding, padding * 2, padding)
            val params = WindowManager.LayoutParams(
                WindowManager.LayoutParams.WRAP_CONTENT, WindowManager.LayoutParams.WRAP_CONTENT,
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE,
                PixelFormat.TRANSLUCENT,
            )
            val margin = (USE_MARGIN_DP * density).toInt()
            params.gravity = Gravity.TOP or Gravity.END
            params.x = margin
            params.y = margin
            manager.addView(view, params)
            useLabel = view
        }
        label.text = text
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit

    override fun onInterrupt() = Unit

    // Overlay pencereleri tüm ekranın koordinatlarını kullanır.
    private fun screen(): Point {
        val manager = getSystemService(WindowManager::class.java)
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val bounds = manager.maximumWindowMetrics.bounds
            Point(bounds.width(), bounds.height())
        } else {
            Point().also {
                @Suppress("DEPRECATION")
                manager.defaultDisplay.getRealSize(it)
            }
        }
    }

    // Telefon hareketi dp'nin dörtte biri biriminde yollar: televizyonun çözünürlüğünden bağımsız aynı hız.
    private fun moveBy(dx: Int, dy: Int) {
        val size = screen()
        val scale = resources.displayMetrics.density * SPEED / MOVE_UNITS_PER_DP
        x = (x + dx * scale).coerceIn(0f, size.x - 1f)
        y = (y + dy * scale).coerceIn(0f, size.y - 1f)
        showCursor()
    }

    private fun tapPoint(nx: Int, ny: Int) {
        val size = screen()
        x = nx / MAX_NORMALIZED * (size.x - 1)
        y = ny / MAX_NORMALIZED * (size.y - 1)
        showCursor()
        gesture(Path().apply { moveTo(x, y) }, TAP_MS)
    }

    // Parmak yönünde sürme: içerik parmakla birlikte gider. Bir çentik ekranın kısa kenarının altıda biri.
    private fun swipe(dxNotches: Int, dyNotches: Int) {
        val size = screen()
        val step = minOf(size.x, size.y) / SCROLL_DIVISOR
        val endX = (x + dxNotches * step).coerceIn(1f, size.x - 2f)
        val endY = (y + dyNotches * step).coerceIn(1f, size.y - 2f)
        if (endX == x && endY == y) return
        showCursor()
        gesture(Path().apply {
            moveTo(x, y)
            lineTo(endX, endY)
        }, SCROLL_MS)
    }

    private fun gesture(path: Path, duration: Long) {
        val stroke = GestureDescription.StrokeDescription(path, 0, duration)
        dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null)
    }

    // İmleç ilk harekette ekranın ortasında çıkar, bir süre hareket olmazsa gizlenir.
    private fun showCursor() {
        main.removeCallbacks(hide)
        main.postDelayed(hide, HIDE_AFTER_MS)
        val view = cursor ?: ImageView(this).also { view ->
            view.setImageResource(R.drawable.ic_cursor)
            val size = (CURSOR_DP * resources.displayMetrics.density).toInt()
            val params = WindowManager.LayoutParams(
                size, size,
                WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
                WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
                    WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
                PixelFormat.TRANSLUCENT,
            ).apply { gravity = Gravity.TOP or Gravity.START }
            getSystemService(WindowManager::class.java).addView(view, params)
            cursor = view
        }
        val params = view.layoutParams as WindowManager.LayoutParams
        params.x = x.toInt()
        params.y = y.toInt()
        getSystemService(WindowManager::class.java).updateViewLayout(view, params)
    }

    private fun hideCursor() {
        cursor?.let { getSystemService(WindowManager::class.java).removeView(it) }
        cursor = null
    }

    // İlk komutta imleç ekranın ortasından başlar; sonra gizlense de yerini korur.
    private fun first() {
        if (x != 0f || y != 0f) return
        val size = screen()
        x = size.x / 2f
        y = size.y / 2f
    }

    companion object {
        private const val CURSOR_DP = 32
        private const val SPEED = 2f
        private const val MOVE_UNITS_PER_DP = 4f
        private const val MAX_NORMALIZED = 65535f
        private const val TAP_MS = 40L
        private const val LONG_PRESS_MS = 700L
        private const val SCROLL_MS = 120L
        private const val SCROLL_DIVISOR = 6f
        private const val HIDE_AFTER_MS = 4000L
        private const val USE_TEXT_SP = 14f
        private const val USE_CORNER_DP = 16f
        private const val USE_PADDING_DP = 6
        private const val USE_MARGIN_DP = 24
        private const val USE_ALPHA = 0.9f

        @Volatile var active: PointerService? = null
            private set

        val isOn: Boolean
            get() = active != null

        // Bağlantının iş parçacığından gelen komutlar ana iş parçacığında uygulanır. Hizmet kapalıysa false.
        private fun post(action: PointerService.() -> Unit): Boolean {
            val service = active ?: return false
            service.main.post {
                service.first()
                service.action()
            }
            return true
        }

        fun move(dx: Int, dy: Int) = post { moveBy(dx, dy) }

        fun click() = post {
            showCursor()
            gesture(Path().apply { moveTo(x, y) }, TAP_MS)
        }

        fun longPress() = post {
            showCursor()
            gesture(Path().apply { moveTo(x, y) }, LONG_PRESS_MS)
        }

        fun scroll(dxNotches: Int, dyNotches: Int) = post { swipe(dxNotches, dyNotches) }

        fun back() = post { performGlobalAction(GLOBAL_ACTION_BACK) }

        // Son uygulamalar, bildirimler, güç menüsü, ekran görüntüsü gibi sistem eylemleri (bkz. TvCommands).
        fun globalAction(id: Int) = post { performGlobalAction(id) }

        fun tapAt(nx: Int, ny: Int) = post { tapPoint(nx, ny) }

        // Kullanım yazısını gösterir (null: kaldırır). Hizmet kapalıysa false; o zaman yazı gösterilemez.
        fun showUse(text: String?): Boolean {
            val service = active ?: return false
            service.main.post { if (active === service) service.showUseLabel(text) }
            return true
        }
    }
}
