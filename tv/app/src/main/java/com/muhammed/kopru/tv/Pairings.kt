package com.muhammed.kopru.tv

import android.content.Context
import java.security.MessageDigest
import java.security.SecureRandom

// Köprü TV ile eşleşen telefon ve bilgisayarlar. Ekranda 6 haneli bir kod görünür. Kodu doğru giren cihaza uzun bir
// anahtar verilir, sonraki bağlantılar bu anahtarla gelir. Anahtarlar sadece bu televizyonda saklanır, ekranda görünmez.
// Kod 5 kez yanlış girilirse yenisi üretilir; her yanlış denemeden sonra 1 saniye beklenir, tahminle bulunamaz.
object Pairings {
    sealed interface Result {
        class Paired(val token: String) : Result

        data object Wrong : Result

        data object Locked : Result
    }

    class Device(val token: String, val name: String, val pairedAt: Long)

    private const val PREFS = "eslesmeler"
    private const val MAX_WRONG = 5
    private const val WRONG_DELAY_MS = 1000L
    private const val TOKEN_LENGTH = 32
    private const val NAME_LIMIT = 64
    private val random = SecureRandom()
    private var wrong = 0

    @Volatile var code: String = newCode()
        private set

    @Synchronized
    fun pair(context: Context, attempt: String, name: String): Result {
        if (!MessageDigest.isEqual(attempt.toByteArray(), code.toByteArray())) {
            Thread.sleep(WRONG_DELAY_MS)
            if (++wrong >= MAX_WRONG) {
                renew()
                return Result.Locked
            }
            return Result.Wrong
        }
        renew()
        return Result.Paired(issue(context, name))
    }

    // Yeni cihaz için anahtar üretip saklar: kod doğru girildiğinde ya da istek ekranda onaylandığında.
    fun issue(context: Context, name: String): String {
        val token = ByteArray(TOKEN_LENGTH / 2).also(random::nextBytes).joinToString("") { "%02x".format(it) }
        prefs(context).edit().putString(token, "${System.currentTimeMillis()}\t${name.take(NAME_LIMIT)}").apply()
        TvState.changed()
        return token
    }

    fun isKnown(context: Context, token: String): Boolean = token.length == TOKEN_LENGTH && prefs(context).contains(token)

    fun devices(context: Context): List<Device> = prefs(context).all.mapNotNull { (token, value) ->
        val fields = (value as? String)?.split('\t', limit = 2)
        if (fields?.size != 2) null else Device(token, fields[1], fields[0].toLongOrNull() ?: 0L)
    }.sortedBy { it.pairedAt }

    fun remove(context: Context, token: String) {
        prefs(context).edit().remove(token).apply()
        TvState.changed()
    }

    private fun renew() {
        wrong = 0
        code = newCode()
        TvState.changed()
    }

    private fun newCode() = "%06d".format(random.nextInt(1_000_000))

    private fun prefs(context: Context) = context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
}
