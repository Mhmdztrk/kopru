package com.muhammed.kopru.tv

import android.app.Activity
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Uri
import android.os.Bundle
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import java.net.Inet4Address
import java.util.Date

// Köprü TV'nin tek ekranı: paylaşımın durumu, eşleşme kodu, televizyonun ağ adresi ve eşleşen cihazlar.
// Kumandayla gezilir; seçili düğme parlak renkle belli olur.
class MainActivity : Activity() {
    private lateinit var shareStatus: TextView
    private lateinit var shareButton: Button
    private lateinit var pairCode: TextView
    private lateinit var address: TextView
    private lateinit var serverError: TextView
    private lateinit var devices: LinearLayout
    private val refresh = Runnable { render() }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        shareStatus = findViewById(R.id.share_status)
        shareButton = findViewById(R.id.share_button)
        pairCode = findViewById(R.id.pair_code)
        address = findViewById(R.id.address)
        serverError = findViewById(R.id.server_error)
        devices = findViewById(R.id.devices)
        shareButton.setOnClickListener {
            if (TvState.sharing) {
                TvService.stopCapture(this)
            } else {
                startActivity(Intent(this, LinkActivity::class.java).setData(Uri.parse("koprutv://${LinkActivity.SHARE}")))
            }
        }
        TvService.start(this)
    }

    override fun onStart() {
        super.onStart()
        TvState.listen(refresh)
        render()
        shareButton.requestFocus()
    }

    override fun onStop() {
        TvState.unlisten(refresh)
        super.onStop()
    }

    private fun render() {
        val viewers = TvState.viewers
        shareStatus.text = when {
            !TvState.sharing -> getString(R.string.share_off)
            viewers > 0 -> getString(R.string.share_on_watching, viewers)
            else -> getString(R.string.share_on)
        }
        shareButton.setText(if (TvState.sharing) R.string.share_stop else R.string.share_start)
        val code = Pairings.code
        pairCode.text = getString(R.string.pair_code, code.substring(0, 3), code.substring(3))
        address.text = localAddress()?.let { getString(R.string.address, it) } ?: getString(R.string.address_unknown)
        serverError.visibility = if (TvState.serverFailed) View.VISIBLE else View.GONE
        renderDevices()
    }

    private fun renderDevices() {
        devices.removeAllViews()
        val list = Pairings.devices(this)
        if (list.isEmpty()) {
            devices.addView(text(getString(R.string.devices_none), secondary = true))
            return
        }
        val format = DateFormat.getDateFormat(this)
        for (device in list) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(0, dp(10), 0, 0)
            }
            val labels = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            labels.addView(text(device.name, secondary = false))
            labels.addView(text(getString(R.string.device_paired, format.format(Date(device.pairedAt))), secondary = true))
            row.addView(labels, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
            val remove = Button(this, null, 0, R.style.TvButton).apply {
                setText(R.string.device_remove)
                setOnClickListener { Pairings.remove(this@MainActivity, device.token) }
            }
            row.addView(remove)
            devices.addView(row)
        }
    }

    private fun text(value: String, secondary: Boolean) = TextView(this).apply {
        text = value
        textSize = if (secondary) 14f else 18f
        setTextColor(getColor(if (secondary) R.color.on_surface_variant else R.color.on_surface))
    }

    private fun localAddress(): String? {
        val manager = getSystemService(ConnectivityManager::class.java) ?: return null
        val properties = manager.getLinkProperties(manager.activeNetwork) ?: return null
        return properties.linkAddresses.map { it.address }
            .firstOrNull { it is Inet4Address && !it.isLoopbackAddress }?.hostAddress
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()
}
