package com.muhammed.kopru

import android.annotation.SuppressLint
import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.os.Bundle
import android.speech.RecognizerIntent
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.button.MaterialButton
import com.google.android.material.textfield.TextInputEditText
import org.json.JSONArray
import java.util.Locale

// Telefon ekranını dokunmatik yüzey ve klavye olarak kullanır.
@SuppressLint("ClickableViewAccessibility")
class TouchpadActivity : AppCompatActivity(), ControlLink.Listener {

    private lateinit var status: TextView
    private lateinit var hint: TextView
    private lateinit var text: TextInputEditText
    private lateinit var keysScroll: View
    private lateinit var prefs: Prefs
    private var link: ControlLink? = null
    private var panel: BottomSheetDialog? = null

    private var carryX = 0f
    private var carryY = 0f
    private var mouseSpeed = 1f
    private var scroll = ScrollNotches(1f, true)
    private lateinit var gestures: TouchpadGestures

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_touchpad)
        applySystemBarInsets(findViewById(R.id.touchpad_root))

        prefs = Prefs(this)
        status = findViewById(R.id.touchpad_status)
        hint = findViewById(R.id.touchpad_hint)
        text = findViewById(R.id.keyboard_text)
        keysScroll = findViewById(R.id.key_row_scroll)
        gestures = TouchpadGestures(resources.displayMetrics.density, object : TouchpadGestures.Output {
            override fun onMove(dx: Float, dy: Float) = moveCursor(dx, dy)

            override fun onScroll(dx: Float, dy: Float) {
                val notches = scroll.add(dy)
                if (notches != 0) link?.send("!scroll $notches")
            }

            override fun onTap(fingers: Int) {
                link?.send(if (fingers >= 2) "!click right" else "!click left")
            }
        })

        findViewById<View>(R.id.touchpad).setOnTouchListener { _, event ->
            onTouchpad(event)
            true
        }
        findViewById<View>(R.id.touchpad_settings).setOnClickListener {
            panel?.dismiss()
            panel = ManagePanel.show(this) { applySettings() }
        }
        holdButton(R.id.mouse_left, "left")
        holdButton(R.id.mouse_right, "right")

        findViewById<View>(R.id.keyboard_send).setOnClickListener { sendText() }
        findViewById<View>(R.id.keyboard_voice).setOnClickListener { startVoice() }
        text.setOnEditorActionListener { _, action, _ ->
            if (action == EditorInfo.IME_ACTION_SEND) {
                sendText()
                true
            } else {
                false
            }
        }

        val keys = findViewById<LinearLayout>(R.id.key_row)
        for (key in QuickKeys.KEYBOARD) {
            val button = LayoutInflater.from(this).inflate(R.layout.item_action_button, keys, false) as MaterialButton
            button.text = key.label
            (button.layoutParams as LinearLayout.LayoutParams).marginEnd = (6 * resources.displayMetrics.density).toInt()
            QuickKeys.bind(button, key) { link?.send(it) }
            keys.addView(button)
        }

        applySettings()
    }

    override fun onStart() {
        super.onStart()
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        link?.stop()
        link = null
        super.onStop()
    }

    override fun onDestroy() {
        panel?.dismiss()
        super.onDestroy()
    }

    @Deprecated("Yeni API AndroidX bağımlılığı istiyor; bu ekran için yeterli.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQUEST_VOICE || resultCode != Activity.RESULT_OK || data == null) return
        val spoken = data.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)?.firstOrNull() ?: return
        link?.sendText(spoken)
    }

    override fun onConnection(connected: Boolean, message: String?) {
        status.text = message.orEmpty()
        status.visibility = if (message == null) View.GONE else View.VISIBLE
    }

    override fun onStatus(enabled: Boolean, rows: JSONArray, message: String?) {
        if (!enabled) {
            status.text = message ?: getString(R.string.control_disabled)
            status.visibility = View.VISIBLE
        }
    }

    private fun applySettings() {
        mouseSpeed = prefs.mouseSpeed
        gestures.tapToClick = prefs.tapToClick
        scroll = ScrollNotches.forSpeed(resources.displayMetrics.density, prefs.scrollSpeed, prefs.naturalScroll)
        hint.setText(if (prefs.tapToClick) R.string.touchpad_hint else R.string.touchpad_hint_no_tap)
        keysScroll.visibility = if (prefs.showKeyBar) View.VISIBLE else View.GONE
        applyKeepScreenOn(prefs.keepScreenOn)
    }

    private fun holdButton(id: Int, button: String) {
        findViewById<View>(id).setOnTouchListener { view, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    view.isPressed = true
                    link?.send("!down $button")
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    view.isPressed = false
                    link?.send("!up $button")
                }
            }
            true
        }
    }

    private fun onTouchpad(event: MotionEvent) {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                carryX = 0f
                carryY = 0f
                scroll.reset()
                gestures.down(event.eventTime, event.x, event.y)
            }
            MotionEvent.ACTION_POINTER_DOWN ->
                gestures.pointerDown(event.pointerCount, event.average(MotionEvent::getX), event.average(MotionEvent::getY))
            MotionEvent.ACTION_POINTER_UP -> gestures.pointerUp(
                event.average(MotionEvent::getX, skip = event.actionIndex),
                event.average(MotionEvent::getY, skip = event.actionIndex),
            )
            MotionEvent.ACTION_MOVE ->
                gestures.move(event.pointerCount, event.average(MotionEvent::getX), event.average(MotionEvent::getY))
            MotionEvent.ACTION_UP -> gestures.up(event.eventTime)
        }
    }

    // Küsurat sonraki harekete kalır, yavaş hareketler kaybolmaz.
    private fun moveCursor(dx: Float, dy: Float) {
        carryX += dx * MOUSE_SPEED * mouseSpeed
        carryY += dy * MOUSE_SPEED * mouseSpeed
        val moveX = carryX.toInt()
        val moveY = carryY.toInt()
        carryX -= moveX
        carryY -= moveY
        if (moveX != 0 || moveY != 0) link?.send("!move $moveX $moveY")
    }

    private fun sendText() {
        val value = text.text?.toString().orEmpty()
        if (value.isEmpty()) return
        link?.sendText(value)
        text.setText("")
    }

    private fun startVoice() {
        val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE, Locale.getDefault().toLanguageTag())
            .putExtra(RecognizerIntent.EXTRA_PROMPT, getString(R.string.voice_prompt))
        try {
            @Suppress("DEPRECATION")
            startActivityForResult(intent, REQUEST_VOICE)
        } catch (_: ActivityNotFoundException) {
            status.setText(R.string.voice_missing)
            status.visibility = View.VISIBLE
        }
    }

    private companion object {
        const val REQUEST_VOICE = 1
        const val MOUSE_SPEED = 1.6f
    }
}

// Parmakların ortalama konumu. skip: hesaba katılmayacak parmak (kalkmakta olan).
fun MotionEvent.average(read: MotionEvent.(Int) -> Float, skip: Int = -1): Float {
    var sum = 0f
    var count = 0
    for (i in 0 until pointerCount) {
        if (i == skip) continue
        sum += read(i)
        count++
    }
    return if (count > 0) sum / count else 0f
}
