package com.muhammed.kopru

import android.app.Activity
import android.os.Build
import android.provider.Settings
import android.util.Base64
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import com.google.android.material.button.MaterialButton
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import java.io.IOException
import java.security.SecureRandom
import kotlin.concurrent.thread

// Bağlantı sayfasındaki "Ağdaki bilgisayarlar": aynı Wi-Fi'da görünür Köprü'leri arar (bkz. LanFinder). Eşleşmemiş
// bilgisayara dokununca bilgisayardan onay istenir, iki ekranda aynı sayı görünür; kabul edilince kod okutulmuş gibi
// eklenir. Eşleşmiş bilgisayara dokununca o seçilir ve Wi-Fi ile bağlanılır.
class LanSection(
    private val activity: Activity,
    private val prefs: Prefs,
    private val onPaired: (Pairing) -> Unit,
    private val onUseKnown: (Computer, LanFinder.Found) -> Unit,
) {
    private val list = activity.findViewById<LinearLayout>(R.id.lan_list)
    private val status = activity.findViewById<TextView>(R.id.lan_status)
    private val searchButton = activity.findViewById<MaterialButton>(R.id.lan_search)
    private var searching = false
    private var lastFound: List<LanFinder.Found> = emptyList()

    init {
        searchButton.setOnClickListener { search() }
    }

    fun search() {
        if (searching) return
        searching = true
        searchButton.isEnabled = false
        showStatus(activity.getString(R.string.lan_searching))
        thread(name = "agda-ara", isDaemon = true) {
            val found = LanFinder.discover()
            activity.runOnUiThread {
                if (activity.isDestroyed) return@runOnUiThread
                searching = false
                searchButton.isEnabled = true
                show(found)
            }
        }
    }

    private fun show(found: List<LanFinder.Found>) {
        lastFound = found
        list.removeAllViews()
        showStatus(if (found.isEmpty()) activity.getString(R.string.lan_none) else null)
        val computers = prefs.computers
        val active = prefs.activeComputer?.id
        for (item in found) {
            val known = computers.firstOrNull { it.pairing?.fingerprint == item.fingerprint }
            val row = activity.layoutInflater.inflate(R.layout.item_computer, list, false)
            row.findViewById<TextView>(R.id.computer_name).text = known?.name ?: item.name
            row.findViewById<TextView>(R.id.computer_detail).text = listOf(
                item.host,
                activity.getString(if (known != null) R.string.lan_paired else R.string.lan_tap_to_connect),
            ).joinToString("  ·  ")
            row.findViewById<View>(R.id.computer_active).visibility =
                if (known != null && known.id == active) View.VISIBLE else View.INVISIBLE
            row.setOnClickListener { if (known != null) onUseKnown(known, item) else pair(item) }
            list.addView(row)
        }
    }

    private fun showStatus(text: String?) {
        status.text = text
        status.visibility = if (text == null) View.GONE else View.VISIBLE
    }

    private fun pair(found: LanFinder.Found) {
        val nonce = ByteArray(NONCE_BYTES).also { SecureRandom().nextBytes(it) }
            .let { Base64.encodeToString(it, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP) }
        val code = Links.pairCode(found.fingerprint, nonce)
        var link: Connection? = null
        var cancelled = false

        val dialog = MaterialAlertDialogBuilder(activity)
            .setTitle(activity.getString(R.string.lan_pair_title, found.name))
            .setMessage(activity.getString(R.string.lan_pair_message, code))
            .setNegativeButton(R.string.link_cancel, null)
            .setCancelable(true)
            .create()
        dialog.setOnDismissListener {
            cancelled = true
            // Bağlantı kapanınca bilgisayardaki soru da kapanır.
            link?.let { open -> thread(name = "eslesme-iptal") { open.close() } }
        }
        dialog.show()

        thread(name = "agdan-eslesme", isDaemon = true) {
            val result = try {
                Result.success(Links.requestPairing(found, phoneName(), nonce) { link = it })
            } catch (e: IOException) {
                Result.failure(e)
            }
            activity.runOnUiThread {
                if (activity.isDestroyed || cancelled) return@runOnUiThread
                dialog.setOnDismissListener(null)
                dialog.dismiss()
                result.onSuccess { pairing ->
                    onPaired(pairing)
                    show(lastFound)
                    showStatus(activity.getString(R.string.lan_pair_done, pairing.name ?: found.name))
                }.onFailure { error ->
                    showStatus(activity.getString(R.string.lan_pair_failed, error.message ?: activity.getString(R.string.file_failed)))
                }
            }
        }
    }

    // Bilgisayardaki onay penceresinde görünen ad: telefonun ayarlardaki adı, yoksa modeli.
    private fun phoneName(): String =
        Settings.Global.getString(activity.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() }
            ?: "${Build.MANUFACTURER} ${Build.MODEL}".trim()

    private companion object {
        const val NONCE_BYTES = 16
    }
}
