package com.muhammed.kopru

import android.annotation.SuppressLint
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager
import org.json.JSONException
import org.json.JSONObject

// Televizyondaki Köprü TV uygulamasıyla bağlantı: TV'nin ekranını gösterir. Biçim tv/TASARIM.md'de.
// Eşleşme Köprü TV'nin ekranında onaylanarak bir kez yapılır (TAP2, bkz. docs/eslesme.md); o bağlantıda görülen
// sertifikanın parmak izi saklanır, sonraki bağlantılar sadece o sertifikaya güvenir.
object TvApp {
    const val PORT = 8775
    const val LINK_OPEN = "koprutv://open"
    const val LINK_SHARE = "koprutv://share"
    const val LINK_PAIR = "koprutv://pair"
    const val LINK_POINTER = "koprutv://pointer"
    private const val COMMAND_KIND = "TCMD"
    private const val COMMAND_VERSION = 1
    private const val COMMAND_READ_TIMEOUT_MS = 20_000
    private const val MAX_COMMAND_REPLY = 16 * 1024 * 1024
    private const val BUFFER_BYTES = 64 * 1024
    private const val POINTER_KIND = "TPTR"
    private const val POINTER_VERSION = 1
    private const val APPROVE_KIND = "TAP2"
    private const val APPROVE_VERSION = 1
    private const val CONNECT_TIMEOUT_MS = 4000
    private const val HANDSHAKE_TIMEOUT_MS = 8000
    private const val PAIR_READ_TIMEOUT_MS = 8000

    // Köprü TV boşta da 2 saniyede bir canlı tutma yollar; bu kadar ses gelmezse bağlantı ölü sayılır.
    private const val SCREEN_READ_TIMEOUT_MS = 15_000
    private const val NAME_LIMIT = 64
    private const val STATUS_OK = 1
    private const val STATUS_REJECTED = 4
    private const val STATUS_BUSY = 5
    private const val STATUS_NONCE = 6
    private const val STATUS_CLOSED = 7

    // Televizyondaki kullanıcının onaylaması beklenir (Köprü TV 2 dakika bekler).
    private const val APPROVE_READ_TIMEOUT_MS = 150_000

    sealed class PairResult {
        class Paired(val token: String, val fingerprint: String) : PairResult()
        object Rejected : PairResult()
        object Busy : PairResult()

        // Köprü TV'nin ana ekranı açık değil (ve yakın zamanda koprutv://pair açılmadı): istek kabul edilmiyor.
        object Closed : PairResult()

        // Televizyondaki Köprü TV bu eşleşmeyi bilmiyor: güncellenmesi gerekir. Eski yönteme geçilmez.
        object Outdated : PairResult()
    }

    // Kod yazmadan eşleşme: Köprü TV ekranında "İzin ver / Reddet" çıkar. Telefon rastgele değerini önce özetiyle
    // bildirir, Köprü TV'nin değerini alınca açar; onNumber iki ekranda da görünmesi gereken sayıyla hemen çağrılır,
    // Köprü TV'nin cevabı ondan sonra beklenir (bkz. PairCheck). Sayı Köprü TV'nin sertifikasını da içerir: araya giren
    // başka bir cihaz aynı sayıyı gösteremez. opened, isteği iptal etmek için kapatılabilecek bağlantıyla çağrılır.
    fun requestApproval(
        host: String,
        deviceName: String,
        opened: (java.io.Closeable) -> Unit,
        onNumber: (String) -> Unit,
    ): PairResult {
        val nonce = PairCheck.newNonce()
        val seen = RecordingTrust()
        val socket = connect(host, seen)
        opened(socket)
        socket.use { open ->
            val certificate = seen.certificate ?: throw IOException("Sertifika görülmedi")
            val fingerprint = fingerprintOf(certificate)
            open.soTimeout = PAIR_READ_TIMEOUT_MS
            val name = utf8Prefix(deviceName, NAME_LIMIT)
            val output = open.outputStream
            output.write(Links.hello(APPROVE_KIND, APPROVE_VERSION, PairCheck.commit(nonce)))
            output.write(name.size)
            output.write(name)
            output.flush()

            val input = DataInputStream(open.inputStream)
            val first = try {
                input.readUnsignedByte()
            } catch (_: EOFException) {
                // Eski Köprü TV tanımadığı isteği cevapsız kapatır.
                return PairResult.Outdated
            }
            val serverNonce = when (first) {
                STATUS_NONCE -> readText(input)
                STATUS_BUSY -> return PairResult.Busy
                STATUS_CLOSED -> return PairResult.Closed
                else -> throw IOException("Köprü TV beklenmeyen bir yanıt verdi")
            }
            if (!PairCheck.isValidNonce(serverNonce)) throw IOException("Köprü TV beklenmeyen bir yanıt verdi")
            val revealed = nonce.toByteArray(Charsets.US_ASCII)
            output.write(revealed.size)
            output.write(revealed)
            output.flush()
            onNumber(PairCheck.number(fingerprint, "", nonce, serverNonce))

            open.soTimeout = APPROVE_READ_TIMEOUT_MS
            val answer = try {
                input.readUnsignedByte()
            } catch (_: EOFException) {
                // Köprü TV soruyu cevapsız kapattı: kabul edilmemiş sayılır.
                return PairResult.Rejected
            }
            return when (answer) {
                STATUS_OK -> PairResult.Paired(readText(input).ifEmpty { throw IOException("Köprü TV anahtar vermedi") }, fingerprint)
                STATUS_REJECTED -> PairResult.Rejected
                else -> throw IOException("Köprü TV beklenmeyen bir yanıt verdi")
            }
        }
    }

    // [u8 uzunluk][ASCII]: Köprü TV'nin değeri ve anahtarı.
    private fun readText(input: DataInputStream): String {
        val bytes = ByteArray(input.readUnsignedByte())
        input.readFully(bytes)
        return bytes.toString(Charsets.US_ASCII)
    }

    // Ad en çok limit bayt: çok baytlı bir harf ortadan bölünmez.
    private fun utf8Prefix(text: String, limit: Int): ByteArray {
        val out = java.io.ByteArrayOutputStream()
        var index = 0
        while (index < text.length) {
            val next = text.offsetByCodePoints(index, 1)
            val letter = text.substring(index, next).toByteArray(Charsets.UTF_8)
            if (out.size() + letter.size > limit) break
            out.write(letter)
            index = next
        }
        return out.toByteArray()
    }

    // Ekran akışı: selam gönderilmiş, KSC3 okumaya hazır bağlantı (ScreenFeed'e verilir).
    fun openScreen(host: String, token: String, fingerprint: String): Connection {
        val socket = connect(host, PinnedTrustManager(fingerprint))
        socket.soTimeout = SCREEN_READ_TIMEOUT_MS
        try {
            socket.outputStream.write(Links.hello(Links.SCREEN_STREAM, ScreenFeed.VERSION, token))
            socket.outputStream.flush()
        } catch (e: IOException) {
            socket.close()
            throw e
        }
        return Connection(socket.inputStream, socket.outputStream, socket)
    }

    // Telefondan fare (TPTR): selam gönderilmiş bağlantı. İlk baytı Köprü TV'nin durumudur (bkz. TvPointer).
    fun openPointer(host: String, token: String, fingerprint: String): Connection {
        val socket = connect(host, PinnedTrustManager(fingerprint))
        socket.soTimeout = PAIR_READ_TIMEOUT_MS
        try {
            socket.outputStream.write(Links.hello(POINTER_KIND, POINTER_VERSION, token))
            socket.outputStream.flush()
        } catch (e: IOException) {
            socket.close()
            throw e
        }
        return Connection(socket.inputStream, socket.outputStream, socket)
    }

    // Tek seferlik komut (TCMD, Köprü TV 1.2): bir satır gider, bir satır JSON gelir (bkz. TvExtras). Köprü TV eski
    // sürümse komutu tanımaz ve cevapsız kapatır: bu durumda OutdatedException atılır.
    fun command(host: String, token: String, fingerprint: String, line: String): JSONObject {
        val socket = connect(host, PinnedTrustManager(fingerprint))
        socket.use { open ->
            open.soTimeout = COMMAND_READ_TIMEOUT_MS
            open.outputStream.write(Links.hello(COMMAND_KIND, COMMAND_VERSION, token))
            open.outputStream.write((line + "\n").toByteArray(Charsets.UTF_8))
            open.outputStream.flush()
            val reply = java.io.ByteArrayOutputStream()
            val buffer = ByteArray(BUFFER_BYTES)
            while (true) {
                val read = open.inputStream.read(buffer)
                if (read < 0) break
                reply.write(buffer, 0, read)
                if (reply.size() > MAX_COMMAND_REPLY) throw IOException("Köprü TV'nin cevabı çok uzun")
                if (buffer[read - 1] == '\n'.code.toByte()) break
            }
            if (reply.size() == 0) throw OutdatedException()
            return try {
                JSONObject(reply.toString(Charsets.UTF_8.name()))
            } catch (e: JSONException) {
                throw IOException("Köprü TV'nin cevabı okunamadı", e)
            }
        }
    }

    // Televizyondaki Köprü TV bu özelliği bilmiyor (1.1 ve öncesi).
    class OutdatedException : IOException("Köprü TV eski")

    // Köprü TV'ye hiç ulaşılamadı (kurulu değil, kapalı ya da TV kapalı).
    class UnreachableException(cause: IOException) : IOException("Köprü TV'ye ulaşılamadı", cause)

    private fun connect(host: String, trust: X509TrustManager): SSLSocket {
        val raw = Socket()
        try {
            raw.tcpNoDelay = true
            raw.connect(InetSocketAddress(host, PORT), CONNECT_TIMEOUT_MS)
        } catch (e: IOException) {
            raw.close()
            throw UnreachableException(e)
        }
        try {
            val context = SSLContext.getInstance("TLS")
            context.init(null, arrayOf(trust), null)
            val socket = context.socketFactory.createSocket(raw, host, PORT, true) as SSLSocket
            socket.soTimeout = HANDSHAKE_TIMEOUT_MS
            socket.startHandshake()
            return socket
        } catch (e: IOException) {
            raw.close()
            throw e
        }
    }

    // İlk eşleşmede sertifika henüz bilinmiyor: kabul edilir ve saklanmak üzere kaydedilir. İki ekranda görünen sayı bu
    // sertifikanın parmak izini de içerir: başka bir cihaza bağlanıldıysa sayılar tutmaz, kullanıcı onaylamaz.
    @SuppressLint("CustomX509TrustManager", "TrustAllX509TrustManager")
    private class RecordingTrust : X509TrustManager {
        @Volatile var certificate: X509Certificate? = null

        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            throw CertificateException("İstemci sertifikası kullanılmıyor")
        }

        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            certificate = chain?.firstOrNull() ?: throw CertificateException("Sertifika yok")
        }

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }
}
