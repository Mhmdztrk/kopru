package com.muhammed.kopru.tv

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import java.util.Locale

// Kod okutmadan eşleşmenin (TAP2) hesapları; kural belgesi docs/eslesme.md. Telefon ve bilgisayar aynı hesabı yapar,
// birim testleri belgedeki test değerleriyle bunu denetler.
//   commit: isteyenin rastgele değerinin özeti. İsteyen değerini ancak televizyonun değerini aldıktan sonra açar;
//           böylece araya giren bir cihaz iki ekranda aynı sayıyı çıkaracak değeri önceden seçemez.
//   sayı  : iki ekranda da görünen altı haneli sayı. Televizyonun sertifika parmak izi de içindedir.
object PairProtocol {
    const val UNNAMED = "Adsız cihaz"
    private const val NONCE_BYTES = 16
    private const val NAME_LIMIT = 40
    private const val HEX = "0123456789abcdef"
    private val random = SecureRandom()

    // 16 rastgele bayt, URL'ye uygun Base64, dolgusuz (22 karakter).
    fun newNonce(): String =
        Base64.getUrlEncoder().withoutPadding().encodeToString(ByteArray(NONCE_BYTES).also(random::nextBytes))

    fun isNonce(value: String): Boolean = value.length in 16..64 &&
        value.all { it in 'A'..'Z' || it in 'a'..'z' || it in '0'..'9' || it == '-' || it == '_' }

    fun isCommit(value: String): Boolean = value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' }

    // SHA-256(nonce), küçük harf onaltılık.
    fun commit(nonce: String): String {
        val hash = sha256(nonce)
        val text = StringBuilder(hash.size * 2)
        for (byte in hash) {
            val value = byte.toInt() and 0xFF
            text.append(HEX[value shr 4]).append(HEX[value and 0x0F])
        }
        return text.toString()
    }

    // Açılan değer önceden gelen özetle aynı mı (zamanlamadan bir şey sızmasın diye sabit sürede karşılaştırılır).
    fun matches(commit: String, nonce: String): Boolean =
        MessageDigest.isEqual(commit(nonce).toByteArray(Charsets.US_ASCII), commit.toByteArray(Charsets.US_ASCII))

    // SHA-256(fpServer|fpClient|nonceC|nonceS) özetinin ilk 4 baytı little-endian, 1.000.000'a göre kalan, "### ###".
    // Köprü TV'de fpServer kendi parmak izi, fpClient boş dize.
    fun number(fpServer: String, fpClient: String, nonceC: String, nonceS: String): String {
        val hash = sha256("$fpServer|$fpClient|$nonceC|$nonceS")
        var value = 0L
        for (index in 3 downTo 0) value = value shl 8 or (hash[index].toLong() and 0xFF)
        value %= 1_000_000
        return String.format(Locale.ROOT, "%03d %03d", value / 1000, value % 1000)
    }

    // İsteyenin adı ekranda böyle görünür: kontrol, biçim ve satır/paragraf ayırıcı karakterler (Cc, Cf, Zl, Zp) atılır,
    // boşluklar teke indirilir, en çok 40 karakter kalır; boş kalırsa "Adsız cihaz".
    fun cleanName(raw: String): String {
        val kept = StringBuilder()
        var space = false
        raw.codePoints().forEach { point ->
            when (Character.getType(point)) {
                Character.CONTROL.toInt(), Character.FORMAT.toInt(),
                Character.LINE_SEPARATOR.toInt(), Character.PARAGRAPH_SEPARATOR.toInt() -> Unit
                Character.SPACE_SEPARATOR.toInt() -> space = kept.isNotEmpty()
                else -> {
                    if (space) kept.append(' ')
                    space = false
                    kept.appendCodePoint(point)
                }
            }
        }
        val text = kept.toString()
        val end = if (text.codePointCount(0, text.length) > NAME_LIMIT) text.offsetByCodePoints(0, NAME_LIMIT) else text.length
        return text.substring(0, end).trimEnd().ifEmpty { UNNAMED }
    }

    private fun sha256(text: String): ByteArray = MessageDigest.getInstance("SHA-256").digest(text.toByteArray(Charsets.UTF_8))
}
