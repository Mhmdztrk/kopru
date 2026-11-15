package com.muhammed.kopru

import android.os.Bundle
import android.os.SystemClock
import android.view.LayoutInflater
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.slider.Slider
import org.json.JSONArray
import org.json.JSONObject
import java.util.Locale

// Bilgisayarın ses çıkışları: her biri için ses düzeyi, susturma ve varsayılan yapma. Liste bilgisayardan gelir.
class SoundActivity : AppCompatActivity(), ControlLink.Listener {

    private lateinit var connection: ConnectionPanel
    private lateinit var statusText: TextView
    private lateinit var panel: View
    private lateinit var devicesView: LinearLayout
    private var link: ControlLink? = null
    private var shownDevices = ""
    private val rows = mutableMapOf<String, Row>()
    private var dragging = false
    private var lastSent = 0L

    private class Row(val slider: Slider, val value: TextView, val mute: MaterialButton, val makeDefault: MaterialButton, val badge: TextView) {
        var muted = false
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_sound)
        applySystemBarInsets(findViewById(R.id.sound_root))
        setUpHeader(R.string.sound_title, Prefs(this).activeComputer?.name.orEmpty())
        connection = ConnectionPanel(this)
        statusText = findViewById(R.id.sound_status)
        panel = findViewById(R.id.sound_panel)
        devicesView = findViewById(R.id.sound_devices)
    }

    override fun onStart() {
        super.onStart()
        connection.connecting()
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        link?.stop()
        link = null
        super.onStop()
    }

    override fun pollRequest() = "audio"

    override fun onConnection(connected: Boolean, message: String?) {
        if (connected) {
            connection.hide()
            return
        }
        connection.failed(message)
        panel.visibility = View.GONE
    }

    // Yeni bir ayar gönderilmişse yolda kalan eski liste kaydırıcıyı geri oynatmaz.
    override fun onPoll(reply: JSONObject) {
        if (!dragging && SystemClock.uptimeMillis() - lastSent >= SETTLE_MS) show(reply)
    }

    private fun show(reply: JSONObject) {
        val message = when {
            !reply.optBoolean("ok") -> reply.optString("error")
            !reply.optBoolean("enabled") -> reply.optString("message")
            else -> null
        }
        statusText.text = message.orEmpty()
        statusText.visibility = if (message == null) View.GONE else View.VISIBLE
        panel.visibility = if (message == null) View.VISIBLE else View.GONE
        if (message != null) return

        val devices = reply.optJSONArray("devices") ?: JSONArray()
        val layout = (0 until devices.length()).joinToString("|") {
            val device = devices.getJSONObject(it)
            "${device.getString("id")}:${device.getString("name")}"
        }
        if (layout != shownDevices) {
            shownDevices = layout
            build(devices)
        }

        for (i in 0 until devices.length()) {
            val device = devices.getJSONObject(i)
            val row = rows[device.getString("id")] ?: continue
            val volume = device.getInt("volume")
            val muted = device.getBoolean("muted")
            val isDefault = device.getBoolean("default")
            row.slider.value = volume.toFloat().coerceIn(0f, 100f)
            row.value.text = percent(volume)
            row.muted = muted
            row.mute.setText(if (muted) R.string.sound_unmute else R.string.sound_mute)
            row.mute.setIconResource(if (muted) R.drawable.ic_volume_off else R.drawable.ic_volume_up)
            row.makeDefault.visibility = if (isDefault) View.GONE else View.VISIBLE
            row.badge.visibility = if (isDefault) View.VISIBLE else View.GONE
        }
    }

    private fun build(devices: JSONArray) {
        devicesView.removeAllViews()
        rows.clear()
        val inflater = LayoutInflater.from(this)
        for (i in 0 until devices.length()) {
            val device = devices.getJSONObject(i)
            val id = device.getString("id")
            val card = inflater.inflate(R.layout.item_sound_device, devicesView, false)
            card.findViewById<TextView>(R.id.sound_name).text = device.getString("name")
            val row = Row(
                card.findViewById(R.id.sound_slider),
                card.findViewById(R.id.sound_value),
                card.findViewById(R.id.sound_mute),
                card.findViewById(R.id.sound_default),
                card.findViewById(R.id.sound_badge),
            )
            row.slider.contentDescription = device.getString("name")
            row.slider.addOnChangeListener { _, value, fromUser ->
                row.value.text = percent(value.toInt())
                if (fromUser) sendLive("audio-set $id ${value.toInt()}")
            }
            row.slider.addOnSliderTouchListener(object : Slider.OnSliderTouchListener {
                override fun onStartTrackingTouch(slider: Slider) {
                    dragging = true
                }

                override fun onStopTrackingTouch(slider: Slider) {
                    dragging = false
                    send("audio-set $id ${slider.value.toInt()}")
                }
            })
            row.mute.setOnClickListener { send("audio-mute $id ${if (row.muted) 0 else 1}") }
            row.makeDefault.setOnClickListener { send("audio-default $id") }
            rows[id] = row
            devicesView.addView(card)
        }
    }

    // Kaydırırken saniyede en fazla on kez gönderilir.
    private fun sendLive(line: String) {
        val now = SystemClock.uptimeMillis()
        if (now - lastSent < LIVE_INTERVAL_MS) return
        send(line)
    }

    private fun send(line: String) {
        val current = link ?: return
        lastSent = SystemClock.uptimeMillis()
        current.ask(line) { reply ->
            if (!reply.optBoolean("ok")) {
                statusText.text = reply.optString("error")
                statusText.visibility = View.VISIBLE
            } else if (!dragging) {
                show(reply)
            }
        }
    }

    private fun percent(value: Int) = String.format(Locale.getDefault(), "%%%d", value)

    private companion object {
        const val SETTLE_MS = 1500L
        const val LIVE_INTERVAL_MS = 100L
    }
}
