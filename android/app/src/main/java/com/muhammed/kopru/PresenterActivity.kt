package com.muhammed.kopru

import android.annotation.SuppressLint
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.os.Bundle
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import androidx.appcompat.app.AppCompatActivity

// Sunum kumandası: büyük önceki/sonraki düğmeleri ve lazer işaretçi. İşaretçi alanı basılı tutulup telefon
// hareket ettirilince bilgisayar ekranında kırmızı nokta gezer; jiroskop sağa-sola ve yukarı-aşağı dönüşü ölçer.
class PresenterActivity : AppCompatActivity(), ControlLink.Listener, SensorEventListener {

    private lateinit var connection: ConnectionPanel
    private lateinit var panel: View
    private lateinit var sensors: SensorManager
    private var gyroscope: Sensor? = null
    private var link: ControlLink? = null
    private var lastEvent = 0L
    private var restX = 0f
    private var restY = 0f

    @SuppressLint("ClickableViewAccessibility")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_presenter)
        applySystemBarInsets(findViewById(R.id.presenter_root))
        setUpHeader(R.string.presenter_title, Prefs(this).activeComputer?.name.orEmpty())
        connection = ConnectionPanel(this)
        panel = findViewById(R.id.presenter_panel)
        // Sunum sırasında ekran kararmasın.
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        sensors = getSystemService(SensorManager::class.java)
        gyroscope = sensors.getDefaultSensor(Sensor.TYPE_GYROSCOPE)

        findViewById<View>(R.id.presenter_previous).setOnClickListener { link?.send("!key left") }
        findViewById<View>(R.id.presenter_next).setOnClickListener { link?.send("!key right") }
        findViewById<View>(R.id.presenter_start).setOnClickListener { link?.send("!key f5") }
        findViewById<View>(R.id.presenter_end).setOnClickListener { link?.send("!key escape") }

        val pointer = findViewById<View>(R.id.presenter_pointer)
        if (gyroscope == null) pointer.visibility = View.GONE
        pointer.setOnTouchListener { view, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    view.isPressed = true
                    startPointing()
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    view.isPressed = false
                    stopPointing()
                }
            }
            true
        }
    }

    override fun onStart() {
        super.onStart()
        connection.connecting()
        link = ControlLink(this, this).also { it.start() }
    }

    override fun onStop() {
        stopPointing()
        link?.stop()
        link = null
        super.onStop()
    }

    override fun onConnection(connected: Boolean, message: String?) {
        if (connected) {
            connection.hide()
            panel.visibility = View.VISIBLE
        } else {
            connection.failed(message)
            panel.visibility = View.GONE
        }
    }

    private fun startPointing() {
        lastEvent = 0L
        restX = 0f
        restY = 0f
        gyroscope?.let { sensors.registerListener(this, it, SensorManager.SENSOR_DELAY_GAME) }
    }

    private fun stopPointing() {
        sensors.unregisterListener(this)
        link?.send("!pointer-off")
    }

    // Telefonun üstü ekrana dönükken sağa-sola dönüş z ekseni, yukarı-aşağı x eksenidir.
    override fun onSensorChanged(event: SensorEvent) {
        if (lastEvent != 0L) {
            val seconds = (event.timestamp - lastEvent) / NANOS_PER_SECOND
            restX += -event.values[2] * seconds * PIXELS_PER_RADIAN
            restY += -event.values[0] * seconds * PIXELS_PER_RADIAN
            val dx = restX.toInt()
            val dy = restY.toInt()
            if (dx != 0 || dy != 0) {
                link?.send("!pointer $dx $dy")
                restX -= dx
                restY -= dy
            }
        }
        lastEvent = event.timestamp
    }

    override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) = Unit

    private companion object {
        const val NANOS_PER_SECOND = 1_000_000_000f
        const val PIXELS_PER_RADIAN = 1400f
    }
}
