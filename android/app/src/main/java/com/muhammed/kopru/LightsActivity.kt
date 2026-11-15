package com.muhammed.kopru

import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.LayoutInflater
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.color.MaterialColors
import com.google.android.material.materialswitch.MaterialSwitch
import com.google.android.material.slider.Slider
import org.json.JSONArray
import org.json.JSONObject
import java.util.Locale

// Bilgisayara bağlı ışıkları yönetme ekranı. Efekt listesi ve son durum bilgisayardan gelir, burası sadece seçim gönderir.
// En sık kullanılan iki ayar, açma kapama ve parlaklık, sayfa kaysa da üstte görünür kalır.
class LightsActivity : AppCompatActivity(), ControlLink.Listener {

    private lateinit var connection: ConnectionPanel
    private lateinit var statusText: TextView
    private lateinit var panel: View
    private lateinit var powerSwitch: MaterialSwitch
    private lateinit var brightnessValue: TextView
    private lateinit var brightnessSlider: Slider
    private lateinit var managedNote: TextView
    private lateinit var releaseButton: MaterialButton
    private lateinit var releaseNote: TextView
    private lateinit var hueBar: HueBar
    private lateinit var speedCard: View
    private lateinit var speedLabel: TextView
    private lateinit var speedSlider: Slider
    private lateinit var ledsLabel: TextView
    private lateinit var ledsSlider: Slider
    private lateinit var effectsView: LinearLayout

    private val main = Handler(Looper.getMainLooper())
    private val swatchViews = mutableMapOf<String, View>()
    private val effectButtons = mutableMapOf<String, MaterialButton>()
    private val effectSpeed = mutableMapOf<String, Boolean>()
    private var effectList = ""
    private var link: ControlLink? = null

    // Kaydırırken aynı ayar saniyede birkaç kez gönderilir, araya giren eski yanıt kaydırıcıyı geri oynatmaz.
    private val pending = linkedMapOf<String, String>()
    private val flushPending = Runnable { flush() }
    private var dragging = false
    private var sentCount = 0
    private var lastSent = 0L

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_lights)
        applySystemBarInsets(findViewById(R.id.lights_root))
        setUpHeader(R.string.lights_title, Prefs(this).activeComputer?.name.orEmpty())
        connection = ConnectionPanel(this)

        statusText = findViewById(R.id.lights_status)
        panel = findViewById(R.id.lights_panel)
        powerSwitch = findViewById(R.id.lights_power)
        brightnessValue = findViewById(R.id.lights_brightness_value)
        brightnessSlider = findViewById(R.id.lights_brightness)
        managedNote = findViewById(R.id.lights_managed_note)
        releaseButton = findViewById(R.id.lights_release)
        releaseNote = findViewById(R.id.lights_release_note)
        hueBar = findViewById(R.id.lights_hue)
        speedCard = findViewById(R.id.lights_speed_card)
        speedLabel = findViewById(R.id.lights_speed_label)
        speedSlider = findViewById(R.id.lights_speed)
        ledsLabel = findViewById(R.id.lights_leds_label)
        ledsSlider = findViewById(R.id.lights_leds)
        effectsView = findViewById(R.id.lights_effects)

        powerSwitch.setOnClickListener { send("power", if (powerSwitch.isChecked) "on" else "off") }
        findViewById<View>(R.id.lights_brightness_down).setOnClickListener { stepBrightness(-1) }
        findViewById<View>(R.id.lights_brightness_up).setOnClickListener { stepBrightness(1) }
        findViewById<View>(R.id.lights_leds_down).setOnClickListener { stepLeds(-1) }
        findViewById<View>(R.id.lights_leds_up).setOnClickListener { stepLeds(1) }
        releaseButton.setOnClickListener { ask("lights-release") }

        setUpSlider(brightnessSlider, "brightness", ::showBrightness)
        setUpSlider(speedSlider, "speed") { speedLabel.text = getString(R.string.lights_speed, it) }
        setUpSlider(ledsSlider, "leds") { ledsLabel.text = getString(R.string.lights_leds, it) }

        hueBar.onChange = { hue ->
            dragging = true
            sendLive("color", hex(Color.HSVToColor(floatArrayOf(hue, 1f, 1f))))
        }
        hueBar.onRelease = {
            dragging = false
            flush()
        }

        val swatches = findViewById<LinearLayout>(R.id.lights_swatches)
        for ((name, color) in SWATCHES) {
            val view = View(this).apply {
                contentDescription = getString(name)
                layoutParams = LinearLayout.LayoutParams(0, dp(SWATCH_HEIGHT_DP), 1f).apply { marginEnd = dp(SWATCH_GAP_DP) }
                setOnClickListener { send("color", color) }
            }
            swatchViews[color] = view
            swatches.addView(view)
        }
        markSwatch(null)
    }

    override fun onStart() {
        super.onStart()
        showStatus(null)
        connection.connecting()
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        main.removeCallbacks(flushPending)
        pending.clear()
        dragging = false
        link?.stop()
        link = null
        super.onStop()
    }

    override fun pollRequest() = "lights"

    override fun onConnection(connected: Boolean, message: String?) {
        if (connected) {
            connection.hide()
            return
        }
        connection.failed(message)
        showStatus(null)
        panel.visibility = View.GONE
    }

    // Yeni bir seçim gönderilmişse yolda kalan eski durum bilgisi ekranı geri almasın.
    override fun onPoll(reply: JSONObject) {
        if (SystemClock.uptimeMillis() - lastSent >= SETTLE_MS) show(reply)
    }

    private fun show(reply: JSONObject) {
        if (dragging || pending.isNotEmpty()) return

        val message = when {
            !reply.optBoolean("ok") -> reply.optString("error")
            !reply.optBoolean("enabled") -> reply.optString("message")
            !reply.getJSONObject("state").optBoolean("available") -> getString(R.string.lights_missing)
            else -> null
        }
        showStatus(message)
        panel.visibility = if (message == null) View.VISIBLE else View.GONE
        if (message != null) return

        val state = reply.getJSONObject("state")
        val managed = state.optBoolean("managed")
        powerSwitch.isChecked = managed && state.optBoolean("on")
        managedNote.visibility = if (managed) View.GONE else View.VISIBLE
        releaseButton.visibility = if (managed) View.VISIBLE else View.GONE
        releaseNote.visibility = if (managed) View.VISIBLE else View.GONE
        setSlider(brightnessSlider, state.optInt("brightness"))
        setSlider(speedSlider, state.optInt("speed"))
        setSlider(ledsSlider, state.optInt("leds"))
        showBrightness(brightnessSlider.value.toInt())
        speedLabel.text = getString(R.string.lights_speed, speedSlider.value.toInt())
        ledsLabel.text = getString(R.string.lights_leds, ledsSlider.value.toInt())

        val color = state.optString("color")
        markSwatch(color)
        val hsv = FloatArray(3)
        Color.colorToHSV(Color.parseColor("#$color"), hsv)
        hueBar.hue = hsv[0]

        reply.optJSONArray("effects")?.let { showEffects(it) }
        val effect = if (managed) state.optString("effect") else ""
        for ((id, button) in effectButtons) markButton(button, id == effect)
        speedCard.alpha = if (effectSpeed[effect] == true) 1f else DISABLED_ALPHA
        speedSlider.isEnabled = effectSpeed[effect] == true
    }

    private fun showStatus(message: String?) {
        statusText.text = message.orEmpty()
        statusText.visibility = if (message.isNullOrEmpty()) View.GONE else View.VISIBLE
    }

    private fun showBrightness(value: Int) {
        brightnessValue.text = String.format(Locale.getDefault(), "%%%d", value)
    }

    private fun setUpSlider(slider: Slider, key: String, label: (Int) -> Unit) {
        slider.addOnChangeListener { _, value, fromUser ->
            label(value.toInt())
            if (fromUser) sendLive(key, value.toInt().toString())
        }
        slider.addOnSliderTouchListener(object : Slider.OnSliderTouchListener {
            override fun onStartTrackingTouch(slider: Slider) {
                dragging = true
            }

            override fun onStopTrackingTouch(slider: Slider) {
                dragging = false
                flush()
            }
        })
    }

    private fun setSlider(slider: Slider, value: Int) {
        slider.value = value.toFloat().coerceIn(slider.valueFrom, slider.valueTo)
    }

    // Düğmeler onluk değerlere oturur: %35'ten yukarı %40, aşağı %30.
    private fun stepBrightness(direction: Int) {
        val value = brightnessSlider.value.toInt()
        val next = if (direction > 0) {
            (value / BRIGHTNESS_STEP + 1) * BRIGHTNESS_STEP
        } else {
            (value - 1) / BRIGHTNESS_STEP * BRIGHTNESS_STEP
        }
        setSlider(brightnessSlider, next)
        send("brightness", brightnessSlider.value.toInt().toString())
    }

    private fun stepLeds(change: Int) {
        setSlider(ledsSlider, ledsSlider.value.toInt() + change)
        send("leds", ledsSlider.value.toInt().toString())
    }

    private fun showEffects(effects: JSONArray) {
        val list = effects.toString()
        if (list == effectList) return
        effectList = list
        effectsView.removeAllViews()
        effectButtons.clear()
        effectSpeed.clear()

        var group: String? = null
        var card: LinearLayout? = null
        var line: LinearLayout? = null
        for (i in 0 until effects.length()) {
            val effect = effects.getJSONObject(i)
            val effectGroup = effect.getString("group")
            if (effectGroup != group) {
                group = effectGroup
                line = null
                card = newCard(effectGroup)
            }

            val id = effect.getString("id")
            effectSpeed[id] = effect.optBoolean("speed")
            val button = newButton(effect.getString("label")) { send("effect", id) }
            effectButtons[id] = button
            val row = line?.takeIf { it.childCount < 2 } ?: newLine().also {
                line = it
                card?.addView(it)
            }
            row.addView(button)
        }
    }

    private fun newCard(title: String): LinearLayout {
        val card = LayoutInflater.from(this).inflate(R.layout.item_action_card, effectsView, false)
        card.findViewById<TextView>(R.id.action_card_title).text = title
        effectsView.addView(card)
        return card.findViewById(R.id.action_card_content)
    }

    private fun newLine() = LinearLayout(this).apply {
        orientation = LinearLayout.HORIZONTAL
        weightSum = 2f
    }

    private fun newButton(label: String, action: () -> Unit) =
        (LayoutInflater.from(this).inflate(R.layout.item_action_button, null) as MaterialButton).apply {
            text = label
            setPadding(dp(BUTTON_SIDE_DP), paddingTop, dp(BUTTON_SIDE_DP), paddingBottom)
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginEnd = dp(6)
            }
            setOnClickListener { action() }
        }

    private fun markButton(button: MaterialButton, selected: Boolean) {
        val background = if (selected) {
            com.google.android.material.R.attr.colorPrimary
        } else {
            com.google.android.material.R.attr.colorSecondaryContainer
        }
        val text = if (selected) {
            com.google.android.material.R.attr.colorOnPrimary
        } else {
            com.google.android.material.R.attr.colorOnSecondaryContainer
        }
        button.backgroundTintList = ColorStateList.valueOf(MaterialColors.getColor(button, background))
        button.setTextColor(MaterialColors.getColor(button, text))
    }

    private fun markSwatch(selected: String?) {
        val edge = MaterialColors.getColor(hueBar, com.google.android.material.R.attr.colorOnSurface)
        val outline = MaterialColors.getColor(hueBar, com.google.android.material.R.attr.colorOutlineVariant)
        for ((color, view) in swatchViews) {
            view.background = GradientDrawable().apply {
                cornerRadius = dp(SWATCH_CORNER_DP).toFloat()
                setColor(Color.parseColor("#$color"))
                if (color == selected) setStroke(dp(SWATCH_EDGE_DP), edge) else setStroke(dp(1), outline)
            }
        }
    }

    private fun sendLive(key: String, value: String) {
        val idle = pending.isEmpty()
        pending[key] = value
        if (idle) main.postDelayed(flushPending, LIVE_INTERVAL_MS)
    }

    private fun flush() {
        main.removeCallbacks(flushPending)
        val lines = pending.map { (key, value) -> "lights-set $key $value" }
        pending.clear()
        lines.forEach { ask(it) }
    }

    private fun send(key: String, value: String) {
        pending.remove(key)
        ask("lights-set $key $value")
    }

    private fun ask(line: String) {
        val current = link ?: return
        val sent = ++sentCount
        lastSent = SystemClock.uptimeMillis()
        current.ask(line) { reply ->
            if (sent == sentCount) show(reply)
        }
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private companion object {
        const val SETTLE_MS = 1500L
        const val LIVE_INTERVAL_MS = 100L
        const val BRIGHTNESS_STEP = 10
        const val BUTTON_SIDE_DP = 10
        const val SWATCH_HEIGHT_DP = 38
        const val SWATCH_GAP_DP = 6
        const val SWATCH_CORNER_DP = 12
        const val SWATCH_EDGE_DP = 3
        const val DISABLED_ALPHA = 0.45f

        fun hex(color: Int) = String.format(Locale.ROOT, "%06X", color and 0xFFFFFF)

        val SWATCHES = listOf(
            R.string.lights_red to "FF0000",
            R.string.lights_orange to "FF5A00",
            R.string.lights_yellow to "FFC800",
            R.string.lights_green to "00FF00",
            R.string.lights_cyan to "00E5FF",
            R.string.lights_blue to "0040FF",
            R.string.lights_purple to "A000FF",
            R.string.lights_pink to "FF2090",
            R.string.lights_white to "FFFFFF",
        )
    }
}
