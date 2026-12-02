package com.muhammed.kopru

import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.content.Context
import android.util.Base64
import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

class Connection(
    val input: InputStream,
    val output: OutputStream,
    private val closer: Closeable,
    // İnternetten gidiyor: görüntü gönderenler kaliteyi buna göre düşürür.
    val viaTunnel: Boolean = false,
) : Closeable {
    override fun close() {
        try {
            closer.close()
        } catch (_: IOException) {
        }
    }
}

// Bilgisayara giden bağlantılar. Akış biçimi bilgisayardaki LinkProtocol.cs ile aynı olmalı.
object Links {
    const val AUDIO_STREAM = "TMC2"
    const val VIDEO_STREAM = "TVID"
    const val CONTROL_STREAM = "TCTL"
    const val SPEAKER_STREAM = "TSPK"
    const val COMPANION_STREAM = "TCMP"
    const val FILE_STREAM = "TFIL"
    const val SCREEN_STREAM = "TSCR"
    const val AUDIO_FRAME: Byte = 1
    const val MUTE_FRAME: Byte = 2

    // Bilgisayardaki BluetoothServer.cs ile aynı olmalı.
    val MIC_SERVICE: UUID = UUID.fromString("5f0e2c1a-7b3d-4e58-9a61-3c2d8f4b1e77")
    val CONTROL_SERVICE: UUID = UUID.fromString("7c1d9e42-3a6f-4b8d-8e15-9f2a6c0d4b31")
    val SPEAKER_SERVICE: UUID = UUID.fromString("a2e6f0b7-58c4-4d19-b3a7-6e1f8c2d9047")
    val COMPANION_SERVICE: UUID = UUID.fromString("c4a1d7e2-96b3-4f0a-8d52-1e7b3f6a0c58")
    private const val PHONE_PAIR_STREAM = "TPH2"
    private const val PAIR_VERSION = 1
    // Bilgisayarın ilk cevabı hemen gelir; kullanıcının onayı için bilgisayar 2 dakika bekler.
    private const val PAIR_REPLY_TIMEOUT_MS = 10_000
    private const val PAIR_TIMEOUT_MS = 150_000
    private const val MAX_REPLY = 4096
    private const val LOOPBACK = "127.0.0.1"
    private const val CONNECT_TIMEOUT_MS = 5000
    private const val HANDSHAKE_TIMEOUT_MS = 8000
    private const val NEEDS_NETWORK = "Bu özellik Bluetooth'ta çalışmaz. Wi-Fi, İnternet ya da USB'yi seçin."
    private const val NO_REMOTE = "Bu bilgisayarın internet adresi yok."

    @SuppressLint("MissingPermission")
    fun openBluetooth(context: Context, address: String, service: UUID = MIC_SERVICE): Connection {
        val adapter = context.getSystemService(BluetoothManager::class.java).adapter
        val socket = adapter.getRemoteDevice(address).createRfcommSocketToServiceRecord(service)
        try {
            socket.connect()
        } catch (e: IOException) {
            socket.close()
            throw e
        }
        return Connection(socket.inputStream, socket.outputStream, socket)
    }

    // Sadece kullanıcının seçtiği yol kullanılır. Çalışmazsa başka yola geçilmez, hangi yoldan bağlı olduğu hep bellidir.
    // Wi-Fi'da bilgisayarın adresine, USB'de adb'nin yönlendirdiği yerel porta, internette tünel adresine bağlanır.
    // Eşleşme her seferinde ayarlardan okunur: Wi-Fi'da adres değişip yeniden bulunduysa yenisi kullanılır.
    fun openTls(prefs: Prefs, mode: LinkMode, readTimeoutMs: Int = 0): Connection {
        val pairing = prefs.pairing ?: throw IOException("Eşleşme yok")
        return when (mode) {
            LinkMode.BLUETOOTH -> throw IOException(NEEDS_NETWORK)
            LinkMode.WIFI -> openWifi(prefs, pairing, readTimeoutMs)
            LinkMode.USB -> openDirect(pairing, LOOPBACK, pairing.port, readTimeoutMs)
            LinkMode.INTERNET -> {
                val remote = pairing.remote ?: throw IOException(NO_REMOTE)
                secure(WebSocketTunnel.open(remote, CONNECT_TIMEOUT_MS), pairing, remote, readTimeoutMs, viaTunnel = true)
            }
        }
    }

    // Kayıtlı adres cevap vermezse bilgisayar ağda parmak iziyle aranır (bkz. LanFinder). Bulunan adres kaydedilir:
    // bilgisayarın adresi değişse de kod yeniden okutulmadan bağlanılır. Sertifika yine parmak iziyle doğrulandığı için
    // ağdaki başka bir cihaz kendini bilgisayar diye gösteremez; adres de ancak doğrulanmış bağlantıdan sonra kaydedilir.
    private fun openWifi(prefs: Prefs, pairing: Pairing, readTimeoutMs: Int): Connection {
        try {
            return openDirect(pairing, pairing.host, pairing.port, readTimeoutMs)
        } catch (e: IOException) {
            // Eski adres artık başka bir cihazda olabilir (sertifika tutmaz): o durumda da aranır.
            val found = LanFinder.find(pairing.fingerprint) ?: throw e
            if (found.host == pairing.host && found.port == pairing.port) throw e
            val link = openDirect(pairing, found.host, found.port, readTimeoutMs)
            prefs.learnAddress(pairing.fingerprint, found.host, found.port)
            return link
        }
    }

    private fun openDirect(pairing: Pairing, host: String, port: Int, readTimeoutMs: Int): Connection {
        val socket = directSocket(pairing, host, port)
        socket.soTimeout = readTimeoutMs
        return Connection(socket.inputStream, socket.outputStream, socket)
    }

    private fun directSocket(pairing: Pairing, host: String, port: Int): SSLSocket {
        val raw = Socket()
        try {
            raw.tcpNoDelay = true
            raw.connect(InetSocketAddress(host, port + 1), CONNECT_TIMEOUT_MS)
        } catch (e: IOException) {
            raw.close()
            throw e
        }
        return secureSocket(raw, pairing, host)
    }

    // Bilgisayarla TLS kurar. Hangi yoldan gelinirse gelinsin sertifika QR'daki parmak iziyle doğrulanır.
    private fun secure(
        carrier: Socket,
        pairing: Pairing,
        host: String,
        readTimeoutMs: Int,
        viaTunnel: Boolean = false,
    ): Connection {
        val socket = secureSocket(carrier, pairing, host)
        socket.soTimeout = readTimeoutMs
        return Connection(socket.inputStream, socket.outputStream, socket, viaTunnel)
    }

    private fun secureSocket(carrier: Socket, pairing: Pairing, host: String): SSLSocket {
        try {
            val context = SSLContext.getInstance("TLS")
            context.init(null, arrayOf(PinnedTrustManager(pairing.fingerprint)), null)
            val socket = context.socketFactory.createSocket(carrier, host, carrier.port, true) as SSLSocket
            socket.soTimeout = HANDSHAKE_TIMEOUT_MS
            socket.startHandshake()
            return socket
        } catch (e: IOException) {
            carrier.close()
            throw e
        }
    }

    // Seçili yola göre bağlanır. Bluetooth'ta servis kanalı akışın türünü belirler, anahtarı da eşleştirme karşılar.
    fun open(context: Context, prefs: Prefs, kind: String, service: UUID, readTimeoutMs: Int = 0): Connection {
        if (prefs.mode == LinkMode.BLUETOOTH) {
            val address = prefs.deviceAddress ?: throw IOException("Bilgisayar seçilmedi")
            return openBluetooth(context, address, service)
        }
        return openPaired(prefs, kind, readTimeoutMs)
    }

    // Kamera, dosya ve ekran için. Bluetooth bunlara yetmez: seçiliyken başka yola geçilmez, hata verilir.
    // version: selamdaki sayı alanı; ekran akışı yeni sürümü bununla ister (bkz. ScreenFeed).
    fun openPaired(prefs: Prefs, kind: String, readTimeoutMs: Int = 0, version: Int = 0): Connection {
        val pairing = prefs.pairing ?: throw IOException("Eşleşme yok")
        val link = openTls(prefs, prefs.mode, readTimeoutMs)
        link.output.write(hello(kind, version, pairing.token))
        link.output.flush()
        return link
    }

    // Kod okutmadan eşleşme (TPH2, bkz. docs/eslesme.md ve PairCheck): ağda bulunan bilgisayardan onay ister. Bağlantı
    // aramada görülen parmak iziyle doğrulanır; sayı da bu parmak iziyle hesaplanır. Telefon değerini önce özetiyle
    // bildirir, bilgisayarın değerini alınca açar ve sayıyı hemen gösterir (onNumber); bilgisayarın cevabı ondan sonra
    // beklenir. Bilgisayar kabul edince kodla verilen eşleşmenin aynısını yollar. Reddedilirse nedeni hata olarak gelir.
    // opened: bağlantı kurulunca çağrılır; kapatılırsa istek iptal olur, bilgisayardaki soru da kapanır.
    // Eski bilgisayar bu isteği tanımaz ve cevapsız kapatır: OutdatedException atılır, eski yönteme geçilmez.
    fun requestPairing(
        found: LanFinder.Found,
        phoneName: String,
        opened: (Connection) -> Unit,
        onNumber: (String) -> Unit,
    ): Pairing {
        val pairing = Pairing(found.host, found.port, "", found.fingerprint)
        val socket = directSocket(pairing, found.host, found.port)
        val link = Connection(socket.inputStream, socket.outputStream, socket)
        opened(link)
        link.use {
            val nonce = PairCheck.newNonce()
            val name = encodeText(phoneName)
            socket.soTimeout = PAIR_REPLY_TIMEOUT_MS
            it.output.write(hello(PHONE_PAIR_STREAM, PAIR_VERSION, null))
            it.output.write("req $name ${PairCheck.commit(nonce)}\n".toByteArray(Charsets.UTF_8))
            it.output.flush()

            val first = readLine(it.input) ?: throw OutdatedException()
            val serverNonce = when {
                first.startsWith("nonce ") -> first.substring(6).trim()
                first.startsWith("err ") -> throw IOException(decodeText(first.substring(4)))
                else -> throw IOException("Bilgisayar yanıt vermedi.")
            }
            if (!PairCheck.isValidNonce(serverNonce)) throw IOException("Bilgisayarın yanıtı okunamadı.")
            it.output.write("reveal $nonce\n".toByteArray(Charsets.UTF_8))
            it.output.flush()
            onNumber(PairCheck.number(found.fingerprint, "", nonce, serverNonce))

            // Bilgisayardaki kullanıcının onaylaması beklenir (bilgisayar 2 dakika bekler).
            socket.soTimeout = PAIR_TIMEOUT_MS
            val reply = readLine(it.input) ?: throw IOException("Bilgisayar bağlantıyı kapattı.")
            when {
                reply.startsWith("ok ") -> {
                    val received = Pairing.parse(decodeText(reply.substring(3)))
                        ?: throw IOException("Bilgisayarın yanıtı okunamadı.")
                    if (received.fingerprint != found.fingerprint) throw IOException("Bilgisayarın kimliği tutmadı.")
                    // Bilgisayarın kendi bildirdiği adres başka bir ağ kartınınki olabilir: ulaşılan adres kalır.
                    return received.copy(host = found.host, port = found.port, name = received.name ?: found.name)
                }
                reply.startsWith("err ") -> throw IOException(decodeText(reply.substring(4)))
                else -> throw IOException("Bilgisayar yanıt vermedi.")
            }
        }
    }

    // Bilgisayardaki Köprü kod okutmadan eşleşmenin bu sürümünü bilmiyor.
    class OutdatedException : IOException("Bilgisayardaki Köprü güncel değil")

    private fun encodeText(text: String): String =
        Base64.encodeToString(text.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)

    private fun decodeText(encoded: String): String = try {
        String(Base64.decode(encoded, Base64.DEFAULT), Charsets.UTF_8)
    } catch (_: IllegalArgumentException) {
        throw IOException("Bilgisayarın yanıtı okunamadı.")
    }

    // Bağlantı satır gelmeden kapandıysa null.
    private fun readLine(input: InputStream): String? {
        val bytes = java.io.ByteArrayOutputStream()
        while (true) {
            val value = input.read()
            if (value < 0) return null
            if (value == '\n'.code) return bytes.toString(Charsets.UTF_8.name())
            if (bytes.size() > MAX_REPLY) throw IOException("Bilgisayarın yanıtı okunamadı.")
            bytes.write(value)
        }
    }

    fun hello(kind: String, sampleRate: Int, token: String?): ByteArray {
        val tokenBytes = token?.toByteArray(Charsets.US_ASCII) ?: ByteArray(0)
        return ByteBuffer.allocate(9 + tokenBytes.size).order(ByteOrder.LITTLE_ENDIAN)
            .put(kind.toByteArray(Charsets.US_ASCII))
            .putInt(sampleRate)
            .put(tokenBytes.size.toByte())
            .put(tokenBytes)
            .array()
    }
}

// Bilgisayarın kendi imzalı sertifikasına sadece QR'daki parmak izi eşleşirse güvenilir.
// Böylece aynı ağdaki başka bir cihaz bilgisayar gibi davranıp sesi alamaz.
@SuppressLint("CustomX509TrustManager")
internal class PinnedTrustManager(private val fingerprint: String) : X509TrustManager {
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("İstemci sertifikası kullanılmıyor")
    }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val certificate = chain?.firstOrNull() ?: throw CertificateException("Sertifika yok")
        if (fingerprintOf(certificate) != fingerprint) throw CertificateException("Parmak izi eşleşmiyor")
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

// Sertifikanın kısa parmak izi: DER'in SHA-256 özetinin ilk 16 baytı, URL'ye uygun Base64. QR'daki ve Köprü TV
// eşleşmesinde saklanan değer budur.
internal fun fingerprintOf(certificate: X509Certificate): String {
    val digest = MessageDigest.getInstance("SHA-256").digest(certificate.encoded).copyOf(16)
    // Android'in Base64'ü yerine Java'nınki: birim testlerinde de çalışır, sonuç aynıdır.
    return java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(digest)
}
