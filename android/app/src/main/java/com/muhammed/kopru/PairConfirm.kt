package com.muhammed.kopru

import android.app.Activity
import android.content.DialogInterface
import android.view.View
import androidx.appcompat.app.AlertDialog
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import java.io.Closeable
import java.io.IOException
import kotlin.concurrent.thread

// Kod okutmadan eşleşmede telefondaki soru (bilgisayarla ve Köprü TV ile, bkz. PairCheck). Önce "bağlanılıyor" yazar;
// karşı tarafın değeri gelince sayıyı gösterip "Sayılar aynı" / "Vazgeç" sorar ve karşı tarafın cevabını beklemeye
// devam eder. Eşleşme ancak iki taraf da onaylayınca kaydedilir: karşı taraf kabul etti VE kullanıcı burada
// "Sayılar aynı"ya bastı. Hangisi önce olursa olsun öteki beklenir. Vazgeç (ya da geri tuşu) bağlantıyı kapatır,
// karşı taraftaki soru da kapanır. attach dışındaki bütün çağrılar arayüz iş parçacığından yapılır.
class PairConfirm<T : Any>(
    activity: Activity,
    title: String,
    connecting: String,
    // Sayının altındaki yazı: ilk gösterilirken, kullanıcı onaylayıp karşı taraf beklenirken, karşı taraf kabul edip
    // kullanıcı beklenirken.
    private val shown: (String) -> String,
    private val waitingRemote: (String) -> String,
    private val waitingUser: (String) -> String,
    private val onPaired: (T) -> Unit,
) {
    @Volatile private var link: Closeable? = null

    // Kullanıcı vazgeçti: arka plandaki iş sonucu bildirmeden bitmeli.
    @Volatile var cancelled = false
        private set

    private var finished = false
    private var number: String? = null
    private var userAgreed = false
    private var accepted: T? = null

    private val dialog: AlertDialog = MaterialAlertDialogBuilder(activity)
        .setTitle(title)
        .setMessage(connecting)
        .setPositiveButton(R.string.pair_numbers_match, null)
        .setNegativeButton(R.string.link_cancel, null)
        .setCancelable(true)
        .create()

    init {
        dialog.setCanceledOnTouchOutside(false)
        dialog.setOnDismissListener { if (!finished) cancel() }
        dialog.show()
        // Sayı gelmeden onaylanacak bir şey yok. Düğme pencereyi kapatmaz: karşı taraf beklenebilir.
        dialog.getButton(DialogInterface.BUTTON_POSITIVE).apply {
            visibility = View.GONE
            setOnClickListener { agree() }
        }
    }

    // Bağlantı kurulunca çağrılır (her iş parçacığından). Kullanıcı o arada vazgeçtiyse bağlantı hemen kapanır.
    fun attach(open: Closeable) {
        link = open
        if (cancelled) closeLink()
    }

    fun showNumber(value: String) {
        if (finished || cancelled) return
        number = value
        dialog.getButton(DialogInterface.BUTTON_POSITIVE).visibility = View.VISIBLE
        render()
    }

    // Karşı taraf kabul etti. Kullanıcı sayıları onayladıysa kaydedilir, onaylamadıysa onun cevabı beklenir.
    fun accepted(result: T) {
        if (finished || cancelled) return
        accepted = result
        if (userAgreed) complete(result) else render()
    }

    // Eşleşme olmadı (ret, hata, süre doldu): soru kapanır, nedeni çağıran gösterir.
    fun close() {
        if (finished) return
        finished = true
        closeLink()
        dialog.dismiss()
    }

    private fun agree() {
        if (finished || cancelled || number == null) return
        userAgreed = true
        dialog.getButton(DialogInterface.BUTTON_POSITIVE).visibility = View.GONE
        val result = accepted
        if (result != null) complete(result) else render()
    }

    private fun complete(result: T) {
        finished = true
        dialog.dismiss()
        onPaired(result)
    }

    private fun render() {
        val shownNumber = number ?: return
        dialog.setMessage(
            when {
                accepted != null -> waitingUser(shownNumber)
                userAgreed -> waitingRemote(shownNumber)
                else -> shown(shownNumber)
            },
        )
    }

    private fun cancel() {
        cancelled = true
        closeLink()
    }

    private fun closeLink() {
        val open = link ?: return
        thread(name = "eslesme-iptal") {
            try {
                open.close()
            } catch (_: IOException) {
                // Zaten kapanmış.
            }
        }
    }
}
