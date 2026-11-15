package com.muhammed.kopru

import android.annotation.SuppressLint
import android.view.MotionEvent
import android.view.View

class QuickKey(val label: String, val lines: List<String>, val repeats: Boolean = false)

// Telefonda zor basılan tuşlar. Ekranı gör ile Fare ve klavye aynı listeyi kullanır.
// Tuş adları bilgisayardaki InputSender ile aynı olmalı.
object QuickKeys {
    private const val REPEAT_DELAY_MS = 400L
    private const val REPEAT_MS = 70L

    val KEYBOARD = listOf(
        key("Enter", "enter"),
        key("Esc", "escape"),
        key("Tab", "tab"),
        key("Alt+Tab", "alt+tab"),
        key("Win+Tab", "win+tab"),
        key("Win", "win"),
        key("Sil", "backspace", repeats = true),
        key("Ctrl+C", "ctrl+c"),
        key("Ctrl+V", "ctrl+v"),
        key("Ctrl+Z", "ctrl+z"),
        key("Del", "delete", repeats = true),
        key("←", "left", repeats = true),
        key("→", "right", repeats = true),
        key("↑", "up", repeats = true),
        key("↓", "down", repeats = true),
    )

    private fun key(label: String, name: String, repeats: Boolean = false) =
        QuickKey(label, listOf("!key $name"), repeats)

    // Kaydırılan çubukta düğmeye değmek tuşa basmak olmasın diye ilk gönderim bırakınca ya da gecikmeden sonra yapılır.
    @SuppressLint("ClickableViewAccessibility")
    fun bind(view: View, key: QuickKey, send: (String) -> Unit) {
        var repeated = false
        view.setOnClickListener {
            if (!repeated) key.lines.forEach(send)
            repeated = false
        }
        if (!key.repeats) return

        val repeat = object : Runnable {
            override fun run() {
                repeated = true
                key.lines.forEach(send)
                view.postDelayed(this, REPEAT_MS)
            }
        }
        view.setOnTouchListener { _, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    repeated = false
                    view.postDelayed(repeat, REPEAT_DELAY_MS)
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> view.removeCallbacks(repeat)
            }
            false
        }
    }
}
