package com.muhammed.kopru.tv

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.math.BigInteger
import java.security.KeyPair
import java.security.SecureRandom
import java.security.Signature
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale
import java.util.TimeZone

// Kendi imzalı X.509 sertifikası. Android'de sertifika üretmenin herkese açık bir yolu yok. Android'in anahtar kasası
// üretebiliyor, ama o anahtarlar TLS'te her cihazda aynı çalışmıyor. Bu yüzden sertifika burada DER biçiminde elle
// yazılıyor, anahtar da sıradan bir Java anahtarı. RSA (Google TV kumandası bunu istiyor) ve EC desteklenir.
object SelfSignedCertificate {
    private const val DAY_MS = 86_400_000L
    private val NULL = byteArrayOf(0x05, 0x00)

    fun create(keyPair: KeyPair, commonName: String, days: Int = 7300): X509Certificate {
        val rsa = keyPair.public.algorithm == "RSA"
        val algorithm = if (rsa) sequence(oid("1.2.840.113549.1.1.11"), NULL) else sequence(oid("1.2.840.10045.4.3.2"))
        val name = sequence(set(sequence(oid("2.5.4.3"), tlv(0x0C, commonName.toByteArray(Charsets.UTF_8)))))
        val now = System.currentTimeMillis()
        val validity = sequence(time(now - DAY_MS), time(now + days * DAY_MS))
        val serial = BigInteger(63, SecureRandom()).add(BigInteger.ONE)
        val tbs = sequence(
            tlv(0xA0, integer(BigInteger.valueOf(2))),
            integer(serial),
            algorithm,
            name,
            validity,
            name,
            keyPair.public.encoded,
        )
        val signer = Signature.getInstance(if (rsa) "SHA256withRSA" else "SHA256withECDSA")
        signer.initSign(keyPair.private)
        signer.update(tbs)
        val der = sequence(tbs, algorithm, tlv(0x03, byteArrayOf(0) + signer.sign()))
        return CertificateFactory.getInstance("X.509").generateCertificate(ByteArrayInputStream(der)) as X509Certificate
    }

    private fun sequence(vararg items: ByteArray) = tlv(0x30, concat(items))

    private fun set(vararg items: ByteArray) = tlv(0x31, concat(items))

    private fun integer(value: BigInteger) = tlv(0x02, value.toByteArray())

    // 2050'den önceki tarihler UTCTime, sonrakiler GeneralizedTime yazılır (X.509 kuralı).
    private fun time(ms: Long): ByteArray {
        val utc = TimeZone.getTimeZone("UTC")
        val year = Calendar.getInstance(utc).apply { timeInMillis = ms }.get(Calendar.YEAR)
        val short = year < 2050
        val format = SimpleDateFormat(if (short) "yyMMddHHmmss'Z'" else "yyyyMMddHHmmss'Z'", Locale.US)
        format.timeZone = utc
        return tlv(if (short) 0x17 else 0x18, format.format(Date(ms)).toByteArray(Charsets.US_ASCII))
    }

    private fun oid(text: String): ByteArray {
        val parts = text.split('.').map { it.toLong() }
        val out = ByteArrayOutputStream()
        out.write((parts[0] * 40 + parts[1]).toInt())
        for (part in parts.drop(2)) {
            val groups = ArrayList<Int>()
            var value = part
            groups += (value and 0x7F).toInt()
            value = value shr 7
            while (value > 0) {
                groups += ((value and 0x7F) or 0x80).toInt()
                value = value shr 7
            }
            for (i in groups.indices.reversed()) out.write(groups[i])
        }
        return tlv(0x06, out.toByteArray())
    }

    private fun tlv(tag: Int, content: ByteArray): ByteArray {
        val out = ByteArrayOutputStream()
        out.write(tag)
        val length = content.size
        when {
            length < 0x80 -> out.write(length)
            length < 0x100 -> {
                out.write(0x81)
                out.write(length)
            }
            length < 0x10000 -> {
                out.write(0x82)
                out.write(length shr 8)
                out.write(length and 0xFF)
            }
            else -> {
                out.write(0x83)
                out.write(length shr 16)
                out.write((length shr 8) and 0xFF)
                out.write(length and 0xFF)
            }
        }
        out.write(content)
        return out.toByteArray()
    }

    private fun concat(items: Array<out ByteArray>): ByteArray {
        val out = ByteArrayOutputStream()
        items.forEach { out.write(it) }
        return out.toByteArray()
    }
}
