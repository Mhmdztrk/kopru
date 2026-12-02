package com.muhammed.kopru

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import java.util.Locale

// Kod okutmadan eşleşmede (bilgisayarla TPH2, Köprü TV ile TAP2) iki ekranda görünen altı haneli sayı. Biçim
// docs/eslesme.md'de; bilgisayardaki ve Köprü TV'deki hesapla aynı olmalı.
// Telefon kendi rastgele değerini önce sadece özetiyle (taahhüt) bildirir, karşı tarafın değerini aldıktan sonra açar.
// Araya giren bir cihaz bir tarafın değerini görmeden öbür tarafa bağlanmak zorunda kalır: iki ekrana aynı sayıyı
// gösterme olasılığı milyonda birdir. Sayı karşı tarafın sertifika parmak izini de içerir.
object PairCheck {
    private const val NONCE_BYTES = 16
    private const val MIN_NONCE = 16
    private const val MAX_NONCE = 64
    private const val NUMBER_RANGE = 1_000_000L
    private const val HEX = "0123456789abcdef"

    private val random = SecureRandom()

    // 16 rastgele bayt, URL'ye uygun Base64, dolgusuz: 22 karakter.
    fun newNonce(): String {
        val bytes = ByteArray(NONCE_BYTES).also { random.nextBytes(it) }
        return Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    }

    // Taahhüt: değerin SHA-256 özeti, küçük harf onaltılık (64 karakter).
    fun commit(nonce: String): String {
        val hash = sha256(nonce)
        val text = StringBuilder(hash.size * 2)
        for (byte in hash) {
            val value = byte.toInt() and 0xFF
            text.append(HEX[value shr 4]).append(HEX[value and 0x0F])
        }
        return text.toString()
    }

    // Karşı taraftan gelen değer: 16-64 karakter, sadece A-Z a-z 0-9 - _.
    fun isValidNonce(value: String): Boolean =
        value.length in MIN_NONCE..MAX_NONCE &&
            value.all { it in 'A'..'Z' || it in 'a'..'z' || it in '0'..'9' || it == '-' || it == '_' }

    // fpClient telefonda hep boş dizedir (sadece bilgisayarlar arası eşleşmede dolu). Sonuç "### ###" biçiminde.
    fun number(fpServer: String, fpClient: String, nonceClient: String, nonceServer: String): String {
        val hash = sha256("$fpServer|$fpClient|$nonceClient|$nonceServer")
        // İlk 4 bayt küçük uçlu (little-endian) işaretsiz 32 bit sayı.
        val value = (hash[0].toLong() and 0xFF) or
            ((hash[1].toLong() and 0xFF) shl 8) or
            ((hash[2].toLong() and 0xFF) shl 16) or
            ((hash[3].toLong() and 0xFF) shl 24)
        val number = (value % NUMBER_RANGE).toInt()
        return String.format(Locale.ROOT, "%03d %03d", number / 1000, number % 1000)
    }

    private fun sha256(text: String): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(text.toByteArray(Charsets.UTF_8))
}
