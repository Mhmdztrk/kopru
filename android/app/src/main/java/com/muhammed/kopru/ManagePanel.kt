package com.muhammed.kopru

import android.app.Activity
import android.view.LayoutInflater
import android.view.View
import android.view.WindowManager
import android.widget.TextView
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.button.MaterialButtonToggleGroup
import com.google.android.material.materialswitch.MaterialSwitch
import com.google.android.material.slider.Slider
import java.util.Locale
import kotlin.math.roundToInt

// Yönetim ayarları: Ekranı gör ile Fare ve klavye ekranlarından açılır.
// Her değişiklik anında kaydedilir, onChanged ile açık ekrana da uygulanır.
object ManagePanel {

    fun show(activity: Activity, onChanged: () -> Unit): BottomSheetDialog {
        val prefs = Prefs(activity)
        val view = LayoutInflater.from(activity).inflate(R.layout.sheet_manage, null)

        speedRow(view, R.id.manage_mouse_speed, R.id.manage_mouse_label, R.string.manage_mouse_speed, prefs.mouseSpeed) {
            prefs.mouseSpeed = it
            onChanged()
        }
        speedRow(view, R.id.manage_scroll_speed, R.id.manage_scroll_label, R.string.manage_scroll_speed, prefs.scrollSpeed) {
            prefs.scrollSpeed = it
            onChanged()
        }

        switchRow(view, R.id.manage_natural, prefs.naturalScroll) {
            prefs.naturalScroll = it
            onChanged()
        }
        switchRow(view, R.id.manage_tap, prefs.tapToClick) {
            prefs.tapToClick = it
            onChanged()
        }
        switchRow(view, R.id.manage_keybar, prefs.showKeyBar) {
            prefs.showKeyBar = it
            onChanged()
        }
        switchRow(view, R.id.manage_keep_on, prefs.keepScreenOn) {
            prefs.keepScreenOn = it
            onChanged()
        }

        val touchNote = view.findViewById<TextView>(R.id.manage_touch_note)
        fun showTouchNote(cursor: Boolean) {
            touchNote.setText(if (cursor) R.string.manage_touch_cursor_note else R.string.manage_touch_direct_note)
        }
        showTouchNote(prefs.screenCursorMode)
        choiceRow(view, R.id.manage_touch, if (prefs.screenCursorMode) R.id.manage_touch_cursor else R.id.manage_touch_direct) {
            val cursor = it == R.id.manage_touch_cursor
            prefs.screenCursorMode = cursor
            showTouchNote(cursor)
            onChanged()
        }
        choiceRow(view, R.id.manage_double, if (prefs.doubleTapZoom) R.id.manage_double_zoom else R.id.manage_double_click) {
            prefs.doubleTapZoom = it == R.id.manage_double_zoom
            onChanged()
        }
        val qualities = listOf(R.id.manage_quality_low, R.id.manage_quality_auto, R.id.manage_quality_high)
        choiceRow(view, R.id.manage_quality, qualities[prefs.screenQuality.coerceIn(qualities.indices)]) {
            prefs.screenQuality = qualities.indexOf(it)
            onChanged()
        }

        return BottomSheetDialog(activity).apply {
            setContentView(view)
            behavior.skipCollapsed = true
            behavior.state = BottomSheetBehavior.STATE_EXPANDED
            show()
        }
    }

    private fun speedRow(root: View, sliderId: Int, labelId: Int, labelText: Int, value: Float, save: (Float) -> Unit) {
        val slider = root.findViewById<Slider>(sliderId)
        val label = root.findViewById<TextView>(labelId)
        fun showLabel(speed: Float) {
            label.text = root.context.getString(labelText, String.format(Locale.getDefault(), "%.1f", speed))
        }
        // Kaydırıcı sadece adımına denk gelen değeri kabul eder.
        val start = ((value * SPEED_STEPS).roundToInt() / SPEED_STEPS).coerceIn(slider.valueFrom, slider.valueTo)
        slider.value = start
        showLabel(start)
        slider.addOnChangeListener { _, speed, fromUser ->
            showLabel(speed)
            if (fromUser) save(speed)
        }
    }

    private fun switchRow(root: View, id: Int, value: Boolean, save: (Boolean) -> Unit) {
        val switch = root.findViewById<MaterialSwitch>(id)
        switch.isChecked = value
        switch.setOnCheckedChangeListener { _, checked -> save(checked) }
    }

    private fun choiceRow(root: View, id: Int, selected: Int, save: (Int) -> Unit) {
        val group = root.findViewById<MaterialButtonToggleGroup>(id)
        group.check(selected)
        group.addOnButtonCheckedListener { _, button, checked ->
            if (checked) save(button)
        }
    }

    private const val SPEED_STEPS = 10f
}

// İki yönetim ekranı da ayarı aynı şekilde uygular.
fun Activity.applyKeepScreenOn(on: Boolean) {
    if (on) {
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    } else {
        window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    }
}
