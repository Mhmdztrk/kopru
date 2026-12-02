package com.muhammed.kopru

import android.app.Activity
import android.os.Build
import android.provider.Settings
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import com.google.android.material.button.MaterialButton
import java.io.IOException
import kotlin.concurrent.thread

// Bağlantı sayfasındaki "Ağdaki bilgisayarlar": aynı Wi-Fi'da görünür Köprü'leri arar (bkz. LanFinder). Eşleşmemiş
// bilgisayara dokununca bilgisayardan onay istenir, iki ekranda aynı sayı görünür; iki tarafta da onaylanınca kod
// okutulmuş gibi eklenir. Eşleşmiş bilgisayara dokununca o seçilir ve Wi-Fi ile bağlanılır. Aramanın cevabı
// doğrulanmamış olduğu için ondan adres öğrenilmez: adres ancak sertifikası doğrulanan bağlantıdan sonra kaydedilir.
class LanSection(
    private val activity: Activity,
    private val prefs: Prefs,
    private val onPaired: (Pairing) -> Unit,
    private val onUseKnown: (Computer) -> Unit,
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
            row.setOnClickListener { if (known != null) onUseKnown(known) else pair(item) }
            list.addView(row)
        }
    }

    private fun showStatus(text: String?) {
        status.text = text
        status.visibility = if (text == null) View.GONE else View.VISIBLE
    }

    // İki ekranda aynı sayı: bilgisayar İzin ver dese de telefon kullanıcı "Sayılar aynı" demeden kaydetmez (bkz. PairConfirm).
    private fun pair(found: LanFinder.Found) {
        val confirm = PairConfirm<Pairing>(
            activity,
            activity.getString(R.string.lan_pair_title, found.name),
            activity.getString(R.string.status_connecting),
            shown = { activity.getString(R.string.lan_pair_message, it) },
            waitingRemote = { activity.getString(R.string.lan_pair_waiting_pc, it) },
            waitingUser = { activity.getString(R.string.lan_pair_waiting_user, it) },
        ) { pairing ->
            if (!activity.isDestroyed) {
                onPaired(pairing)
                show(lastFound)
                showStatus(activity.getString(R.string.lan_pair_done, pairing.name ?: found.name))
            }
        }

        thread(name = "agdan-eslesme", isDaemon = true) {
            val result = try {
                Result.success(
                    Links.requestPairing(found, phoneName(), opened = confirm::attach) { number ->
                        activity.runOnUiThread { confirm.showNumber(number) }
                    },
                )
            } catch (e: IOException) {
                Result.failure(e)
            }
            activity.runOnUiThread {
                if (activity.isDestroyed || confirm.cancelled) return@runOnUiThread
                result.onSuccess { confirm.accepted(it) }.onFailure { error ->
                    confirm.close()
                    val reason = when (error) {
                        is Links.OutdatedException -> activity.getString(R.string.lan_pair_outdated)
                        else -> error.message ?: activity.getString(R.string.file_failed)
                    }
                    showStatus(activity.getString(R.string.lan_pair_failed, reason))
                }
            }
        }
    }

    // Bilgisayardaki onay penceresinde görünen ad: telefonun ayarlardaki adı, yoksa modeli.
    private fun phoneName(): String =
        Settings.Global.getString(activity.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() }
            ?: "${Build.MANUFACTURER} ${Build.MODEL}".trim()
}
