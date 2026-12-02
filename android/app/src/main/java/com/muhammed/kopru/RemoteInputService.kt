package com.muhammed.kopru

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.ComponentName
import android.content.Context
import android.graphics.Path
import android.graphics.PixelFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.util.Base64
import android.view.Gravity
import android.view.WindowManager
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.ImageView

// Bilgisayarın faresi ve klavyesiyle telefonu kullanma. Android buna sadece erişilebilirlik servisi olarak izin
// veriyor; kullanıcı ayarlardan bir kez açar. Fare ekranda bir imleç gezdirir, tıklama dokunma olur; tuşlar
// odaktaki yazı alanına yazılır. Kenar geçişinde imleç telefonun sol kenarından çıkınca fare bilgisayara döner.
class RemoteInputService : AccessibilityService() {

    private val main = Handler(Looper.getMainLooper())
    private var cursor: ImageView? = null
    private var x = 0f
    private var y = 0f
    private var pressedAt = 0L

    override fun onServiceConnected() {
        active = this
    }

    override fun onDestroy() {
        hideCursor()
        active = null
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit

    override fun onInterrupt() = Unit

    // Biçim: "show", "hide", "move dx dy", "down", "up", "back", "home", "scroll n", "text <base64>", "key backspace|enter".
    private fun handle(line: String) {
        val parts = line.split(' ')
        when (parts[0]) {
            "show" -> showCursor()
            "hide" -> hideCursor()
            "move" -> if (parts.size == 3) moveBy(parts[1].toFloatOrNull() ?: 0f, parts[2].toFloatOrNull() ?: 0f)
            "down" -> pressedAt = SystemClock.uptimeMillis()
            "up" -> tap(SystemClock.uptimeMillis() - pressedAt >= LONG_PRESS_MS)
            "back" -> performGlobalAction(GLOBAL_ACTION_BACK)
            "home" -> performGlobalAction(GLOBAL_ACTION_HOME)
            "scroll" -> parts.getOrNull(1)?.toIntOrNull()?.let { scroll(it) }
            "text" -> parts.getOrNull(1)?.let { encoded ->
                val text = try {
                    String(Base64.decode(encoded, Base64.DEFAULT), Charsets.UTF_8)
                } catch (_: IllegalArgumentException) {
                    // Bozuk yazı: yok sayılır.
                    return
                }
                type(text)
            }
            "key" -> when (parts.getOrNull(1)) {
                "backspace" -> erase()
                "enter" -> enter()
            }
        }
    }

    private fun screen() = resources.displayMetrics

    private fun showCursor() {
        if (cursor != null) return
        x = screen().widthPixels / 2f
        y = screen().heightPixels / 2f
        val view = ImageView(this).apply { setImageResource(R.drawable.ic_cursor) }
        val size = (CURSOR_DP * screen().density).toInt()
        val params = WindowManager.LayoutParams(
            size, size,
            WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
            PixelFormat.TRANSLUCENT,
        ).apply { gravity = Gravity.TOP or Gravity.START }
        getSystemService(WindowManager::class.java).addView(view, params)
        cursor = view
        place()
    }

    private fun hideCursor() {
        cursor?.let { getSystemService(WindowManager::class.java).removeView(it) }
        cursor = null
    }

    private fun moveBy(dx: Float, dy: Float) {
        if (cursor == null) showCursor()
        val next = x + dx * SPEED
        // Kenar geçişi: telefonun sol kenarından taşan fare bilgisayara döner.
        if (next < 0 && dx < 0) {
            CompanionService.send("input-exit", "")
            hideCursor()
            return
        }
        x = next.coerceIn(0f, screen().widthPixels - 1f)
        y = (y + dy * SPEED).coerceIn(0f, screen().heightPixels - 1f)
        place()
    }

    private fun place() {
        val view = cursor ?: return
        val params = view.layoutParams as WindowManager.LayoutParams
        params.x = x.toInt()
        params.y = y.toInt()
        getSystemService(WindowManager::class.java).updateViewLayout(view, params)
    }

    private fun tap(long: Boolean) {
        val path = Path().apply { moveTo(x, y) }
        gesture(path, if (long) LONG_PRESS_GESTURE_MS else TAP_MS)
    }

    // Tekerlek bir çentikte ekranın sekizde biri kadar kaydırır; aşağı tekerlek içeriği yukarı iter.
    private fun scroll(notches: Int) {
        val distance = -notches * screen().heightPixels / SCROLL_DIVISOR
        val endY = (y + distance).coerceIn(1f, screen().heightPixels - 1f)
        val path = Path().apply {
            moveTo(x, y)
            lineTo(x, endY)
        }
        gesture(path, SCROLL_MS)
    }

    private fun gesture(path: Path, duration: Long) {
        val stroke = GestureDescription.StrokeDescription(path, 0, duration)
        dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null)
    }

    private fun focusedField(): AccessibilityNodeInfo? =
        rootInActiveWindow?.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)?.takeIf { it.isEditable }

    // Yazı imlecin olduğu yere eklenir; seçili yazı varsa onun yerine geçer.
    private fun type(text: String) {
        val field = focusedField() ?: return
        val current = if (field.isShowingHintText) "" else field.text?.toString().orEmpty()
        val start = field.textSelectionStart.takeIf { it in 0..current.length } ?: current.length
        val end = field.textSelectionEnd.takeIf { it in start..current.length } ?: start
        replace(field, current.substring(0, start) + text + current.substring(end), start + text.length)
    }

    private fun erase() {
        val field = focusedField() ?: return
        val current = if (field.isShowingHintText) "" else field.text?.toString().orEmpty()
        val end = field.textSelectionEnd.takeIf { it in 0..current.length } ?: current.length
        val start = field.textSelectionStart.takeIf { it in 0..end } ?: end
        if (start == end && start == 0) return
        val from = if (start == end) start - 1 else start
        replace(field, current.substring(0, from) + current.substring(end), from)
    }

    private fun enter() {
        val field = focusedField() ?: return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            field.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
        } else {
            type("\n")
        }
    }

    private fun replace(field: AccessibilityNodeInfo, text: String, caret: Int) {
        field.performAction(
            AccessibilityNodeInfo.ACTION_SET_TEXT,
            Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text) },
        )
        field.performAction(
            AccessibilityNodeInfo.ACTION_SET_SELECTION,
            Bundle().apply {
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, caret)
                putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, caret)
            },
        )
    }

    companion object {
        private const val CURSOR_DP = 28
        private const val SPEED = 1.6f
        private const val TAP_MS = 40L
        private const val LONG_PRESS_MS = 500L
        private const val LONG_PRESS_GESTURE_MS = 700L
        private const val SCROLL_MS = 180L
        private const val SCROLL_DIVISOR = 8f

        @Volatile private var active: RemoteInputService? = null

        // Bilgisayardan gelen satır; servis kapalıysa ya da bu bilgisayara telefonu fare ve klavyeyle kullanma izni
        // verilmediyse yok sayılır (bkz. Grants). İzin bu arada kapatıldıysa ekrandaki imleç de kalkar.
        fun handle(line: String) {
            val service = active ?: return
            val allowed = Prefs(service).linkedGrants.remoteInput
            service.main.post {
                if (allowed) service.handle(line) else service.hideCursor()
            }
        }

        fun isEnabled(context: Context): Boolean {
            val enabled = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES).orEmpty()
            return enabled.contains(ComponentName(context, RemoteInputService::class.java).flattenToString())
        }
    }
}
