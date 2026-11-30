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
    private const val PHONE_PAIR_STREAM = "TPHN"
    // Bilgisayardaki kullanıcının onaylaması beklenir (bilgisayar 3 dakika bekler).
    private const val PAIR_TIMEOUT_MS = 3 * 60_000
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
        val raw = Socket()
        try {
            raw.tcpNoDelay = true
            raw.connect(InetSocketAddress(host, port + 1), CONNECT_TIMEOUT_MS)
        } catch (e: IOException) {
            raw.close()
            throw e
        }
        return secure(raw, pairing, host, readTimeoutMs)
    }

    // Bilgisayarla TLS kurar. Hangi yoldan gelinirse gelinsin sertifika QR'daki parmak iziyle doğrulanır.
    private fun secure(
        carrier: Socket,
        pairing: Pairing,
        host: String,
        readTimeoutMs: Int,
        viaTunnel: Boolean = false,
    ): Connection {
        try {
            val context = SSLContext.getInstance("TLS")
            context.init(null, arrayOf(PinnedTrustManager(pairing.fingerprint)), null)
            val socket = context.socketFactory.createSocket(carrier, host, carrier.port, true) as SSLSocket
            socket.soTimeout = HANDSHAKE_TIMEOUT_MS
            socket.startHandshake()
            socket.soTimeout = readTimeoutMs
            return Connection(socket.inputStream, socket.outputStream, socket, viaTunnel)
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

    // Kod okutmadan eşleşme: ağda bulunan bilgisayardan onay ister (bilgisayardaki PhonePairing.cs ile aynı olmalı).
    // Bağlantı aramada görülen parmak iziyle doğrulanır; code, bilgisayarda görünmesi gereken sayıdır (bkz. pairCode).
    // Bilgisayar kabul edince kodla verilen eşleşmenin aynısını yollar. Reddedilirse nedeni hata olarak gelir.
    // opened: bağlantı kurulunca çağrılır; kapatılırsa istek iptal olur, bilgisayardaki soru da kapanır.
    fun requestPairing(found: LanFinder.Found, phoneName: String, nonce: String, opened: (Connection) -> Unit): Pairing {
        val pairing = Pairing(found.host, found.port, "", found.fingerprint)
        val link = openDirect(pairing, found.host, found.port, PAIR_TIMEOUT_MS)
        opened(link)
        link.use {
            val name = Base64.encodeToString(phoneName.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
            it.output.write(hello(PHONE_PAIR_STREAM, 0, null))
            it.output.write("req $name $nonce\n".toByteArray(Charsets.UTF_8))
            it.output.flush()
            val reply = readLine(it.input) ?: throw IOException("Bilgisayar yanıt vermedi.")
            val text = { encoded: String ->
                String(Base64.decode(encoded, Base64.DEFAULT), Charsets.UTF_8)
            }
            when {
                reply.startsWith("ok ") -> {
                    val received = Pairing.parse(text(reply.substring(3)))
                        ?: throw IOException("Bilgisayarın yanıtı okunamadı.")
                    if (received.fingerprint != found.fingerprint) throw IOException("Bilgisayarın kimliği tutmadı.")
                    // Bilgisayarın kendi bildirdiği adres başka bir ağ kartınınki olabilir: ulaşılan adres kalır.
                    return received.copy(host = found.host, port = found.port, name = received.name ?: found.name)
                }
                reply.startsWith("err ") -> throw IOException(text(reply.substring(4)))
                else -> throw IOException("Bilgisayar yanıt vermedi.")
            }
        }
    }

    // İki ekranda da görünen altı haneli sayı. Bilgisayardaki ComputerPeers.VerificationCode ile aynı hesap.
    fun pairCode(fingerprint: String, nonce: String): String {
        val pair = if (fingerprint < nonce) fingerprint + nonce else nonce + fingerprint
        val hash = MessageDigest.getInstance("SHA-256").digest(pair.toByteArray(Charsets.US_ASCII))
        val number = ByteBuffer.wrap(hash, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int.toUInt() % 1_000_000u
        return String.format(java.util.Locale.ROOT, "%03d %03d", (number / 1000u).toInt(), (number % 1000u).toInt())
    }

    private fun readLine(input: InputStream): String? {
        val bytes = java.io.ByteArrayOutputStream()
        while (true) {
            val value = input.read()
            if (value < 0) return null
            if (value == '\n'.code) return bytes.toString(Charsets.UTF_8.name())
            if (bytes.size() > MAX_REPLY) return null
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
    return Base64.encodeToString(digest, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)
}
