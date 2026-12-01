package com.muhammed.kopru

import android.annotation.SuppressLint
import android.util.Base64
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.security.SecureRandom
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
// Eşleşme TV'nin ekranındaki 6 haneli kodla bir kez yapılır; o bağlantıda görülen sertifikanın parmak izi saklanır,
// sonraki bağlantılar sadece o sertifikaya güvenir.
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
    private const val PAIR_KIND = "TPAR"
    private const val PAIR_VERSION = 1
    private const val CONNECT_TIMEOUT_MS = 4000
    private const val HANDSHAKE_TIMEOUT_MS = 8000
    private const val PAIR_READ_TIMEOUT_MS = 8000

    // Köprü TV boşta da 2 saniyede bir canlı tutma yollar; bu kadar ses gelmezse bağlantı ölü sayılır.
    private const val SCREEN_READ_TIMEOUT_MS = 15_000
    private const val NAME_LIMIT = 64
    private const val STATUS_OK = 1
    private const val STATUS_WRONG = 2
    private const val STATUS_LOCKED = 3
    private const val STATUS_REJECTED = 4
    private const val STATUS_BUSY = 5
    private const val APPROVE_KIND = "TAPR"
    private const val NONCE_BYTES = 16

    // Televizyondaki kullanıcının onaylaması beklenir (Köprü TV 2 dakika bekler).
    private const val APPROVE_READ_TIMEOUT_MS = 150_000

    sealed class PairResult {
        class Paired(val token: String, val fingerprint: String) : PairResult()
        object WrongCode : PairResult()
        object Locked : PairResult()
        object Rejected : PairResult()
        object Busy : PairResult()

        // Televizyondaki Köprü TV onayla eşleşmeyi bilmiyor (1.0): kodla eşleşmek gerekir.
        object Outdated : PairResult()
    }

    // Kod yazmadan eşleşme: Köprü TV ekranında "İzin ver / Reddet" çıkar. Bağlantı kurulunca onCode, iki ekranda da
    // görünmesi gereken sayıyla ve isteği iptal etmek için kapatılabilecek bağlantıyla çağrılır. Sayı Köprü TV'nin
    // sertifikasından ve bu isteğin rastgele değerinden hesaplanır: araya giren başka bir cihaz aynı sayıyı üretemez.
    fun requestApproval(host: String, deviceName: String, onCode: (String, java.io.Closeable) -> Unit): PairResult {
        val nonce = ByteArray(NONCE_BYTES).also { SecureRandom().nextBytes(it) }
            .let { Base64.encodeToString(it, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP) }
        val seen = RecordingTrust()
        val socket = connect(host, seen)
        socket.use { open ->
            val certificate = seen.certificate ?: throw IOException("Sertifika görülmedi")
            val fingerprint = fingerprintOf(certificate)
            onCode(Links.pairCode(fingerprint, nonce), open)
            open.soTimeout = APPROVE_READ_TIMEOUT_MS
            val name = deviceName.toByteArray(Charsets.UTF_8).let { if (it.size > NAME_LIMIT) it.copyOf(NAME_LIMIT) else it }
            val output = open.outputStream
            output.write(Links.hello(APPROVE_KIND, PAIR_VERSION, nonce))
            output.write(name.size)
            output.write(name)
            output.flush()
            val input = DataInputStream(open.inputStream)
            val status = try {
                input.readUnsignedByte()
            } catch (_: EOFException) {
                // Eski Köprü TV tanımadığı isteği cevapsız kapatır.
                return PairResult.Outdated
            }
            return when (status) {
                STATUS_OK -> {
                    val token = ByteArray(input.readUnsignedByte())
                    input.readFully(token)
                    PairResult.Paired(token.toString(Charsets.US_ASCII), fingerprint)
                }
                STATUS_REJECTED -> PairResult.Rejected
                STATUS_BUSY -> PairResult.Busy
                else -> throw IOException("Köprü TV beklenmeyen bir yanıt verdi")
            }
        }
    }

    fun pair(host: String, code: String, deviceName: String): PairResult {
        val seen = RecordingTrust()
        val socket = connect(host, seen)
        socket.use { open ->
            open.soTimeout = PAIR_READ_TIMEOUT_MS
            val name = deviceName.toByteArray(Charsets.UTF_8).let { if (it.size > NAME_LIMIT) it.copyOf(NAME_LIMIT) else it }
            val output = open.outputStream
            output.write(Links.hello(PAIR_KIND, PAIR_VERSION, code))
            output.write(name.size)
            output.write(name)
            output.flush()
            val input = DataInputStream(open.inputStream)
            return when (input.readUnsignedByte()) {
                STATUS_OK -> {
                    val token = ByteArray(input.readUnsignedByte())
                    input.readFully(token)
                    val certificate = seen.certificate ?: throw IOException("Sertifika görülmedi")
                    PairResult.Paired(token.toString(Charsets.US_ASCII), fingerprintOf(certificate))
                }
                STATUS_WRONG -> PairResult.WrongCode
                STATUS_LOCKED -> PairResult.Locked
                else -> throw IOException("Köprü TV beklenmeyen bir yanıt verdi")
            }
        }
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

    // İlk eşleşmede sertifika henüz bilinmiyor: kabul edilir ve saklanmak üzere kaydedilir. Kod doğru değilse
    // TV jeton vermez, yani yanlış bir cihaza bağlanılsa da eşleşme olmaz.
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
