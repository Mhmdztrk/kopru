package com.muhammed.kopru

import android.app.Activity
import android.view.View
import android.widget.TextView
import java.io.IOException
import kotlin.concurrent.thread

// Kontrol ekranlarının ortak üst kısmı: geri düğmesi, büyük başlık ve bilgisayarın adı.
fun Activity.setUpHeader(title: Int, subtitle: String) {
    findViewById<View>(R.id.header_back).setOnClickListener { finish() }
    findViewById<TextView>(R.id.header_title).setText(title)
    findViewById<TextView>(R.id.header_subtitle).text = subtitle
}

// Bağlanırken ve bağlanılamayınca ekranın ortasındaki köprü. Bağlantı kurulunca gizlenir, sayfa görünür.
// Bilgisayarın ağ adresi biliniyorsa bağlanılamayınca oradan açılabilir.
class ConnectionPanel(private val activity: Activity) {
    private val panel = activity.findViewById<View>(R.id.connection_panel)
    private val bridge = activity.findViewById<BridgeView>(R.id.connection_bridge)
    private val title = activity.findViewById<TextView>(R.id.connection_title)
    private val route = activity.findViewById<TextView>(R.id.connection_route)
    private val detail = activity.findViewById<TextView>(R.id.connection_detail)
    private val wake = activity.findViewById<View>(R.id.connection_wake)

    init {
        wake.setOnClickListener { wakeComputer() }
    }

    val isShown: Boolean
        get() = panel.visibility == View.VISIBLE

    fun connecting() {
        bridge.state = BridgeView.State.CONNECTING
        title.setText(R.string.connection_connecting)
        detail.text = ""
        show(withWake = false)
    }

    fun failed(message: String?) {
        bridge.state = BridgeView.State.FAILED
        title.setText(R.string.connection_failed)
        detail.text = message.orEmpty()
        show(withWake = Prefs(activity).macAddress != null)
    }

    fun hide() {
        panel.visibility = View.GONE
    }

    private fun show(withWake: Boolean) {
        val prefs = Prefs(activity)
        val mode = activity.getString(
            when (prefs.mode) {
                LinkMode.BLUETOOTH -> R.string.mode_bluetooth
                LinkMode.WIFI -> R.string.mode_wifi
                LinkMode.USB -> R.string.mode_usb
                LinkMode.INTERNET -> R.string.mode_internet
            },
        )
        route.text = activity.getString(R.string.companion_connected_text, prefs.activeComputer?.name.orEmpty(), mode)
        detail.visibility = if (detail.text.isNullOrEmpty()) View.GONE else View.VISIBLE
        wake.visibility = if (withWake) View.VISIBLE else View.GONE
        panel.visibility = View.VISIBLE
    }

    private fun wakeComputer() {
        val mac = Prefs(activity).macAddress ?: return
        thread(name = "bilgisayari-ac") {
            val message = try {
                WakeOnLan.send(mac)
                R.string.wake_sent
            } catch (_: IOException) {
                R.string.wake_failed
            }
            activity.runOnUiThread {
                if (!activity.isDestroyed && isShown) {
                    detail.setText(message)
                    detail.visibility = View.VISIBLE
                }
            }
        }
    }
}
