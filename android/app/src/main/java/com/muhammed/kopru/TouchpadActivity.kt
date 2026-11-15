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
import kotlin.math.abs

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

    private var startX = 0f
    private var startY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var carryX = 0f
    private var carryY = 0f
    private var downTime = 0L
    private var moved = false
    private var maxPointers = 0

    private var mouseSpeed = 1f
    private var tapToClick = true
    private var scroll = ScrollNotches(1f, true)
    private var tapSlop = 0f

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_touchpad)
        applySystemBarInsets(findViewById(R.id.touchpad_root))

        prefs = Prefs(this)
        status = findViewById(R.id.touchpad_status)
        hint = findViewById(R.id.touchpad_hint)
        text = findViewById(R.id.keyboard_text)
        keysScroll = findViewById(R.id.key_row_scroll)
        tapSlop = TAP_SLOP_DP * resources.displayMetrics.density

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
        tapToClick = prefs.tapToClick
        scroll = ScrollNotches.forSpeed(resources.displayMetrics.density, prefs.scrollSpeed, prefs.naturalScroll)
        hint.setText(if (tapToClick) R.string.touchpad_hint else R.string.touchpad_hint_no_tap)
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
                startX = event.x
                startY = event.y
                lastX = event.x
                lastY = event.y
                carryX = 0f
                carryY = 0f
                downTime = event.eventTime
                moved = false
                maxPointers = 1
                scroll.reset()
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                maxPointers = maxOf(maxPointers, event.pointerCount)
                startX = average(event, MotionEvent::getX)
                startY = average(event, MotionEvent::getY)
                lastY = startY
            }
            // Kalkan parmak ortalamadan çıkar; hesaba katılmazsa sayfa sıçrar.
            MotionEvent.ACTION_POINTER_UP -> lastY = average(event, MotionEvent::getY, skip = event.actionIndex)
            MotionEvent.ACTION_MOVE -> if (maxPointers >= 2) moveTwoFingers(event) else moveOneFinger(event)
            MotionEvent.ACTION_UP -> {
                if (tapToClick && !moved && event.eventTime - downTime < TAP_MS) {
                    link?.send(if (maxPointers >= 2) "!click right" else "!click left")
                }
            }
        }
    }

    private fun moveOneFinger(event: MotionEvent) {
        if (abs(event.x - startX) + abs(event.y - startY) > tapSlop) moved = true

        // Küsurat sonraki harekete kalır, yavaş hareketler kaybolmaz.
        carryX += (event.x - lastX) * MOUSE_SPEED * mouseSpeed
        carryY += (event.y - lastY) * MOUSE_SPEED * mouseSpeed
        val moveX = carryX.toInt()
        val moveY = carryY.toInt()
        carryX -= moveX
        carryY -= moveY
        if (moveX != 0 || moveY != 0) link?.send("!move $moveX $moveY")
        lastX = event.x
        lastY = event.y
    }

    // İki parmak kalktıktan sonra kalan parmak imleci oynatmaz: yoksa imleç son anda kayar.
    private fun moveTwoFingers(event: MotionEvent) {
        if (event.pointerCount < 2) return
        val x = average(event, MotionEvent::getX)
        val y = average(event, MotionEvent::getY)
        if (abs(x - startX) + abs(y - startY) > tapSlop) moved = true

        val notches = scroll.add(y - lastY)
        if (notches != 0) link?.send("!scroll $notches")
        lastY = y
    }

    private fun average(event: MotionEvent, read: MotionEvent.(Int) -> Float, skip: Int = -1): Float {
        var sum = 0f
        var count = 0
        for (i in 0 until event.pointerCount) {
            if (i == skip) continue
            sum += event.read(i)
            count++
        }
        return if (count > 0) sum / count else 0f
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
        const val TAP_SLOP_DP = 8f
        const val TAP_MS = 250L
    }
}
