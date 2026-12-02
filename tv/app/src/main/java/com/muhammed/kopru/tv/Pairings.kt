package com.muhammed.kopru.tv

import android.content.Context
import android.os.SystemClock
import java.security.SecureRandom

// Köprü TV ile eşleşen telefon ve bilgisayarlar. Eşleşme isteği televizyonda onaylanınca (TAP2, bkz. TvService)
// cihaza uzun bir anahtar verilir, sonraki bağlantılar bu anahtarla gelir. Anahtarlar sadece bu televizyonda saklanır,
// ekranda görünmez.
// Eşleşme isteği sadece Köprü TV'nin ana ekranı açıkken ya da koprutv://pair bağlantısından sonraki 2 dakikada kabul
// edilir; televizyonda kimse bakmıyorken gelen istek hemen "eşleşme kapalı" cevabı alır.
object Pairings {
    class Device(val token: String, val name: String, val pairedAt: Long)

    private const val PREFS = "eslesmeler"
    private const val TOKEN_LENGTH = 32
    private const val LINK_WINDOW_MS = 2 * 60_000L
    private val random = SecureRandom()

    // Ana ekran (MainActivity) şu an önde mi.
    @Volatile var screenOpen = false

    @Volatile private var linkOpenedAt = 0L

    fun linkOpened() {
        linkOpenedAt = SystemClock.elapsedRealtime()
    }

    fun isOpen(): Boolean {
        if (screenOpen) return true
        val at = linkOpenedAt
        return at != 0L && SystemClock.elapsedRealtime() - at < LINK_WINDOW_MS
    }

    // Yeni cihaz için anahtar üretip saklar: istek ekranda onaylandığında. name önceden temizlenmiş olmalı.
    fun issue(context: Context, name: String): String {
        val token = ByteArray(TOKEN_LENGTH / 2).also(random::nextBytes).joinToString("") { "%02x".format(it) }
        prefs(context).edit().putString(token, "${System.currentTimeMillis()}\t$name").apply()
        TvState.changed()
        return token
    }

    fun isKnown(context: Context, token: String): Boolean = token.length == TOKEN_LENGTH && prefs(context).contains(token)

    // Anahtarın sahibi cihazın adı; anahtar tanınmıyorsa null.
    fun name(context: Context, token: String): String? {
        if (token.length != TOKEN_LENGTH) return null
        return prefs(context).getString(token, null)?.split('\t', limit = 2)?.getOrNull(1)
    }

    fun devices(context: Context): List<Device> = prefs(context).all.mapNotNull { (token, value) ->
        val fields = (value as? String)?.split('\t', limit = 2)
        if (fields?.size != 2) null else Device(token, fields[1], fields[0].toLongOrNull() ?: 0L)
    }.sortedBy { it.pairedAt }

    // Cihazı unutur ve açık bağlantılarını hemen kapatır (izleme ve yönetme anında biter).
    fun remove(context: Context, token: String) {
        prefs(context).edit().remove(token).apply()
        Sessions.close(token)
        TvState.changed()
    }

    private fun prefs(context: Context) = context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
}
