package com.muhammed.kopru.tv

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import java.util.Date

// Köprü TV'nin tek ekranı: paylaşımın durumu, eşleşme, televizyonun ağ adresi ve eşleşen cihazlar.
// Kumandayla gezilir; seçili düğme parlak renkle belli olur. Eşleşme istekleri bu ekran öndeyken kabul edilir
// (bkz. Pairings.isOpen).
class MainActivity : Activity() {
    private lateinit var shareStatus: TextView
    private lateinit var shareButton: Button
    private lateinit var address: TextView
    private lateinit var serverError: TextView
    private lateinit var devices: LinearLayout
    private lateinit var requestPanel: View
    private lateinit var requestText: TextView
    private lateinit var requestAddress: TextView
    private lateinit var requestWarning: TextView
    private lateinit var requestCode: TextView
    private lateinit var requestAccept: Button
    private lateinit var requestReject: Button
    private lateinit var pairPanel: View
    private lateinit var pointerStatus: TextView
    private var shownRequest: TvState.Request? = null
    private val refresh = Runnable { render() }
    private val enableAccept = Runnable { setAcceptEnabled(true) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        shareStatus = findViewById(R.id.share_status)
        shareButton = findViewById(R.id.share_button)
        address = findViewById(R.id.address)
        serverError = findViewById(R.id.server_error)
        devices = findViewById(R.id.devices)
        requestPanel = findViewById(R.id.request_panel)
        requestText = findViewById(R.id.request_text)
        requestAddress = findViewById(R.id.request_address)
        requestWarning = findViewById(R.id.request_warning)
        requestCode = findViewById(R.id.request_code)
        requestAccept = findViewById(R.id.request_accept)
        requestReject = findViewById(R.id.request_reject)
        pairPanel = findViewById(R.id.pair_panel)
        pointerStatus = findViewById(R.id.pointer_status)
        findViewById<Button>(R.id.pointer_button).setOnClickListener { LinkActivity.openAccessibilitySettings(this) }
        requestAccept.setOnClickListener { answer(true) }
        requestReject.setOnClickListener { answer(false) }
        keysOnly(requestAccept)
        keysOnly(requestReject)
        // Ekrana dokunulmuş olsa da (dokunma kipinde) Reddet seçili gelebilsin.
        requestReject.isFocusableInTouchMode = true
        shareButton.setOnClickListener {
            if (TvState.sharing) {
                TvService.stopCapture(this)
            } else {
                startActivity(
                    Intent(this, LinkActivity::class.java)
                        .setData(Uri.parse("koprutv://${LinkActivity.SHARE}"))
                        .putExtra(LinkActivity.EXTRA_FROM_SCREEN, true),
                )
            }
        }
        TvService.start(this)
    }

    override fun onStart() {
        super.onStart()
        TvState.listen(refresh)
        // Bekleyen istek yeniymiş gibi gösterilir: Reddet seçili, İzin ver 2 saniye pasif.
        shownRequest = null
        render()
        if (shownRequest == null) shareButton.requestFocus()
    }

    override fun onResume() {
        super.onResume()
        Pairings.screenOpen = true
    }

    override fun onPause() {
        Pairings.screenOpen = false
        super.onPause()
    }

    override fun onStop() {
        TvState.unlisten(refresh)
        requestAccept.removeCallbacks(enableAccept)
        super.onStop()
    }

    // Sadece ekranda gösterilen isteği cevaplar: o sırada istek değiştiyse basış yenisine sayılmaz.
    private fun answer(accept: Boolean) {
        val request = shownRequest ?: return
        if (request === TvState.request) request.answer(accept)
    }

    // Onay düğmeleri dokunmayı yok sayar, sadece kumandanın tuşlarıyla basılır: eşleşmiş bir cihaz telefondan fareyle
    // uzaktan dokunarak yeni bir cihaza izin veremez.
    @SuppressLint("ClickableViewAccessibility")
    private fun keysOnly(button: Button) {
        button.setOnTouchListener { _, _ -> true }
    }

    private fun setAcceptEnabled(enabled: Boolean) {
        requestAccept.isEnabled = enabled
        requestAccept.isFocusable = enabled
    }

    private fun render() {
        val viewers = TvState.viewers
        shareStatus.text = when {
            !TvState.sharing -> getString(R.string.share_off)
            viewers > 0 -> getString(R.string.share_on_watching, viewers)
            else -> getString(R.string.share_on)
        }
        shareButton.setText(if (TvState.sharing) R.string.share_stop else R.string.share_start)
        address.text = TvCommands.localAddress(this)?.let { getString(R.string.address, it) } ?: getString(R.string.address_unknown)
        serverError.visibility = if (TvState.serverFailed) View.VISIBLE else View.GONE
        pointerStatus.setText(if (PointerService.isOn) R.string.pointer_on else R.string.pointer_off)
        renderRequest()
        renderDevices()
    }

    // Eşleşme isteği gelince onay paneli eşleşme açıklamasının yerine görünür. Reddet seçili gelir; İzin ver ilk
    // 2 saniye basılamaz, böylece o an kumandada Tamam'a basan biri yanlışlıkla izin vermez.
    private fun renderRequest() {
        val request = TvState.request
        requestPanel.visibility = if (request != null) View.VISIBLE else View.GONE
        pairPanel.visibility = if (request != null) View.GONE else View.VISIBLE
        if (request != null) {
            requestText.text = getString(R.string.request_text, request.name)
            requestAddress.text = getString(R.string.request_address, request.source.hostAddress)
            requestWarning.visibility = if (request.sameName) View.VISIBLE else View.GONE
            requestCode.text = request.number
        }
        if (request !== shownRequest) {
            shownRequest = request
            requestAccept.removeCallbacks(enableAccept)
            if (request != null) {
                setAcceptEnabled(false)
                requestReject.requestFocus()
                requestAccept.postDelayed(enableAccept, ACCEPT_DELAY_MS)
            } else {
                shareButton.requestFocus()
            }
        }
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

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private companion object {
        const val ACCEPT_DELAY_MS = 2000L
    }
}
