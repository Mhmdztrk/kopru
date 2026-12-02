package com.muhammed.kopru

import java.io.Closeable
import java.io.File
import java.io.IOException
import java.math.BigInteger
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.PrivateKey
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.security.interfaces.RSAPublicKey
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import javax.net.ssl.KeyManager
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager
import kotlin.concurrent.thread

// Google TV'nin kendi kumanda yöntemi (Android TV Remote, 2. sürüm). Televizyona bir şey kurmak gerekmez: telefondaki
// Google TV uygulaması da bunu kullanır. Telefon kendi sertifikasıyla bağlanır; televizyon bu sertifikaya, ekranında
// çıkan kod bir kez girilince güvenir (eşleşme 6467'de). Sonra tuşlar, ses, yazı ve uygulama bağlantıları 6466'dan gider.
// Biçim: github.com/tronikos/androidtvremote2 (polo.proto, remotemessage.proto).
object TvKeys {
    const val HOME = 3
    const val BACK = 4
    const val UP = 19
    const val DOWN = 20
    const val LEFT = 21
    const val RIGHT = 22
    const val OK = 23
    const val VOLUME_UP = 24
    const val VOLUME_DOWN = 25
    const val POWER = 26
    const val PLAY_PAUSE = 85
    const val REWIND = 89
    const val FAST_FORWARD = 90
    const val MUTE = 164
    const val SETTINGS = 176

    const val SHORT = 3
    const val START_LONG = 1
    const val END_LONG = 2

    const val PAIRING_PORT = 6467
    const val REMOTE_PORT = 6466
}

// Telefonun televizyonlara kendini tanıttığı anahtar ve sertifika. Bir kez üretilir ve hep aynı kalır: televizyon
// eşleşmede bu sertifikayı tanır, değişirse yeniden eşleşmek gerekir.
class TvIdentity private constructor(
    val keyManagers: Array<KeyManager>,
    val certificate: X509Certificate,
) {
    companion object {
        private const val ALIAS = "kopru"
        private val PASSWORD = "kopru-tv".toCharArray()

        @Volatile private var cached: TvIdentity? = null

        // İlk seferde RSA anahtarı üretmek bir iki saniye sürebilir: arayüz iş parçacığında çağrılmaz.
        @Synchronized
        fun load(file: File): TvIdentity {
            cached?.let { return it }
            val store = KeyStore.getInstance("PKCS12")
            if (file.exists()) {
                try {
                    file.inputStream().use { store.load(it, PASSWORD) }
                } catch (_: Exception) {
                    store.load(null, null)
                }
            } else {
                store.load(null, null)
            }
            if (!store.containsAlias(ALIAS)) {
                val generator = KeyPairGenerator.getInstance("RSA")
                generator.initialize(2048)
                val pair = generator.generateKeyPair()
                val certificate = SelfSignedCertificate.create(pair, "Kopru")
                store.setKeyEntry(ALIAS, pair.private, PASSWORD, arrayOf(certificate))
                val temporary = File(file.parentFile, file.name + ".yeni")
                temporary.outputStream().use { store.store(it, PASSWORD) }
                if (!temporary.renameTo(file)) {
                    file.delete()
                    temporary.renameTo(file)
                }
            }
            val factory = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            factory.init(store, PASSWORD)
            val certificate = store.getCertificate(ALIAS) as X509Certificate
            // Anahtarın gerçekten okunabildiği burada anlaşılır: bozuk dosyada hata buradan çıkar.
            store.getKey(ALIAS, PASSWORD) as PrivateKey
            return TvIdentity(factory.keyManagers, certificate).also { cached = it }
        }
    }
}

// Televizyonla TLS. Televizyonun sertifikası kendi imzalı ve eşleşmeden önce bilinmiyor: eşleşmede hepsi kabul edilir,
// eşleşmedeki gizli değer zaten iki tarafın sertifikasına bağlı olduğu için araya giren biri kodu doğrulatamaz.
// Eşleşmede (ya da eski kayıtlarda ilk başarılı bağlantıda) görülen sertifikanın parmak izi saklanır; sonraki
// bağlantılar sadece o sertifikaya güvenir (pin). Başka bir sertifika gelirse CertificateChangedException atılır.
internal object TvTls {
    private const val CONNECT_TIMEOUT_MS = 5000
    private const val HANDSHAKE_TIMEOUT_MS = 8000

    // Televizyona ulaşılamazsa sıradan IOException, ulaşılıp TLS kurulamazsa HandshakeException atılır. Eşleşmemiş
    // telefonun sertifikasını televizyon el sıkışmada reddeder; bu bazen TLS uyarısı, bazen kopan bağlantı olarak gelir.
    fun connect(identity: TvIdentity, host: String, port: Int, pin: String? = null): SSLSocket {
        val trust = ServerPin(pin)
        val context = SSLContext.getInstance("TLS")
        context.init(identity.keyManagers, arrayOf(trust), null)
        val raw = Socket()
        try {
            raw.tcpNoDelay = true
            raw.connect(InetSocketAddress(host, port), CONNECT_TIMEOUT_MS)
        } catch (e: IOException) {
            raw.close()
            throw e
        }
        try {
            val socket = context.socketFactory.createSocket(raw, host, port, true) as SSLSocket
            socket.soTimeout = HANDSHAKE_TIMEOUT_MS
            socket.startHandshake()
            return socket
        } catch (e: IOException) {
            raw.close()
            if (trust.changed) throw CertificateChangedException(e)
            throw HandshakeException(e)
        }
    }

    class HandshakeException(cause: IOException) : IOException("TLS kurulamadı", cause)

    // Bu adresteki cihaz kayıtlı televizyonun sertifikasını göstermedi: başka bir cihaz olabilir, kumandayla yeniden
    // eşleşmek gerekir.
    class CertificateChangedException(cause: IOException) : IOException("Televizyonun sertifikası değişti", cause)

    // pin yoksa her sertifika kabul edilir (eşleşme ve parmak izi henüz bilinmeyen eski kayıt); varsa sadece o.
    @android.annotation.SuppressLint("CustomX509TrustManager", "TrustAllX509TrustManager")
    private class ServerPin(private val pin: String?) : X509TrustManager {
        @Volatile var changed = false

        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            throw CertificateException("İstemci sertifikası beklenmiyor")
        }

        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            if (pin == null) return
            val certificate = chain?.firstOrNull() ?: throw CertificateException("Sertifika yok")
            if (fingerprintOf(certificate) != pin) {
                changed = true
                throw CertificateException("Televizyonun sertifikası değişti")
            }
        }

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }
}

// Eşleşme: start() televizyonda kodu çıkarır, finish() kullanıcının yazdığı kodu doğrular.
class TvPairing(
    private val identity: TvIdentity,
    private val host: String,
    private val clientName: String,
    private val port: Int = TvKeys.PAIRING_PORT,
) : Closeable {

    // Kod yanlış yazıldıysa (ilk iki harf tutmadıysa) televizyona hiç gönderilmez, aynı bağlantıyla yeniden denenir.
    enum class Result { PAIRED, WRONG_CODE, REJECTED }

    private var socket: SSLSocket? = null
    private var serverCertificate: X509Certificate? = null

    // Eşleşmede görülen televizyon sertifikasının parmak izi: eşleşince saklanır, kumanda sonra sadece ona güvenir.
    val serverFingerprint: String?
        get() = serverCertificate?.let(::fingerprintOf)

    fun start() {
        val open = TvTls.connect(identity, host, port)
        socket = open
        open.soTimeout = READ_TIMEOUT_MS
        serverCertificate = open.session.peerCertificates.firstOrNull() as? X509Certificate
            ?: throw IOException("Televizyonun sertifikası yok")
        send(outer { message(PAIRING_REQUEST) { text(1, SERVICE_NAME).text(2, clientName) } })
        while (true) {
            val reply = receive()
            when {
                reply.has(PAIRING_REQUEST_ACK) -> send(
                    outer {
                        message(OPTIONS) {
                            message(1) { number(1, ENCODING_HEX).number(2, CODE_LENGTH) }
                            number(3, ROLE_INPUT)
                        }
                    },
                )
                reply.has(OPTIONS) -> send(
                    outer {
                        message(CONFIGURATION) {
                            message(1) { number(1, ENCODING_HEX).number(2, CODE_LENGTH) }
                            number(2, ROLE_INPUT)
                        }
                    },
                )
                reply.has(CONFIGURATION_ACK) -> return
                else -> throw IOException("Televizyon beklenmeyen bir yanıt verdi")
            }
        }
    }

    fun finish(code: String): Result {
        val clean = code.trim().uppercase()
        if (!isValidCode(clean)) return Result.WRONG_CODE
        val server = serverCertificate?.publicKey as? RSAPublicKey ?: throw IOException("Eşleşme başlamadı")
        val client = identity.certificate.publicKey as RSAPublicKey
        val secret = secret(client.modulus, client.publicExponent, server.modulus, server.publicExponent, clean)
        if (secret[0] != clean.substring(0, 2).toInt(16).toByte()) return Result.WRONG_CODE
        send(outer { message(SECRET) { bytes(1, secret) } })
        return try {
            val reply = receive()
            if (reply.has(SECRET_ACK)) Result.PAIRED else Result.REJECTED
        } catch (_: PairingStatusException) {
            Result.REJECTED
        }
    }

    override fun close() {
        try {
            socket?.close()
        } catch (_: IOException) {
        }
        socket = null
    }

    private fun outer(build: ProtoWriter.() -> Unit) =
        ProtoWriter().number(1, PROTOCOL_VERSION).number(2, STATUS_OK).apply(build).toByteArray()

    private fun send(message: ByteArray) {
        val open = socket ?: throw IOException("Bağlantı yok")
        ProtoFrames.write(open.outputStream, message)
    }

    private fun receive(): ProtoFields {
        val open = socket ?: throw IOException("Bağlantı yok")
        val reply = ProtoFields.parse(ProtoFrames.read(open.inputStream))
        val status = reply.number(2)
        if (status != STATUS_OK.toLong()) throw PairingStatusException(status)
        return reply
    }

    class PairingStatusException(status: Long) : IOException("Televizyon eşleşmeyi kabul etmedi ($status)")

    companion object {
        private const val PROTOCOL_VERSION = 2
        private const val STATUS_OK = 200
        private const val PAIRING_REQUEST = 10
        private const val PAIRING_REQUEST_ACK = 11
        private const val OPTIONS = 20
        private const val CONFIGURATION = 30
        private const val CONFIGURATION_ACK = 31
        private const val SECRET = 40
        private const val SECRET_ACK = 41
        private const val ENCODING_HEX = 3
        private const val CODE_LENGTH = 6
        private const val ROLE_INPUT = 1
        private const val SERVICE_NAME = "atvremote"
        private const val READ_TIMEOUT_MS = 10_000

        fun isValidCode(code: String) = code.length == CODE_LENGTH && code.all { it in '0'..'9' || it in 'A'..'F' || it in 'a'..'f' }

        // Gizli değer: iki sertifikanın RSA sayıları ve kodun son dört harfi. Kodun ilk iki harfi bu özetin ilk baytıdır,
        // yanlış yazılan kod televizyona gitmeden anlaşılır.
        fun secret(
            clientModulus: BigInteger,
            clientExponent: BigInteger,
            serverModulus: BigInteger,
            serverExponent: BigInteger,
            code: String,
        ): ByteArray {
            val digest = MessageDigest.getInstance("SHA-256")
            digest.update(unsigned(clientModulus))
            digest.update(unsigned(clientExponent))
            digest.update(unsigned(serverModulus))
            digest.update(unsigned(serverExponent))
            digest.update(hex(code.substring(2)))
            return digest.digest()
        }

        // Java'nın BigInteger baytlarında baştaki işaret sıfırı olabilir; protokol en kısa işaretsiz biçimi ister.
        fun unsigned(value: BigInteger): ByteArray {
            val bytes = value.toByteArray()
            return if (bytes.size > 1 && bytes[0].toInt() == 0) bytes.copyOfRange(1, bytes.size) else bytes
        }

        private fun hex(text: String) = ByteArray(text.length / 2) { text.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    }
}

// Kumanda oturumu. Televizyon her 5 saniyede bir yoklar, yanıt verilir. Bağlantı koparsa sessizce yeniden kurulur.
// Dinleyici arka plan iş parçacığından çağrılır.
// pin: televizyonun saklanan sertifika parmak izi. Başka sertifika gelirse bağlanılmaz (CERTIFICATE_CHANGED). Yoksa
// (eski kayıt) ilk başarılı bağlantıdaki sertifika onRemoteCertificate ile bildirilir ve saklanır.
class TvRemote(
    private val identity: TvIdentity,
    private val host: String,
    private val listener: Listener,
    private val port: Int = TvKeys.REMOTE_PORT,
    @Volatile private var pin: String? = null,
) {
    enum class State { CONNECTING, CONNECTED, UNREACHABLE, NEEDS_PAIRING, CERTIFICATE_CHANGED }

    class Info(val on: Boolean, val app: String, val volume: Int, val volumeMax: Int, val muted: Boolean)

    interface Listener {
        fun onRemoteState(state: State)

        fun onRemoteInfo(info: Info)

        // Parmak izi bilinmeyen televizyona ilk kez bağlanıldı: bundan sonra sadece bu sertifikaya güvenilir.
        fun onRemoteCertificate(fingerprint: String) {}
    }

    @Volatile private var running = false
    @Volatile private var socket: SSLSocket? = null
    @Volatile private var writer: ExecutorService? = null
    private var reader: Thread? = null

    @Volatile var connected = false
        private set

    private var features = FEATURES
    private var on = false
    private var app = ""
    private var volume = -1
    private var volumeMax = 0
    private var muted = false
    @Volatile private var imeCounter = 0
    @Volatile private var fieldCounter = 0
    private var hasImeCounter = false
    private var hasFieldCounter = false

    fun start() {
        if (running) return
        running = true
        reader = thread(name = "tv-kumanda") { loop() }
    }

    fun stop() {
        running = false
        connected = false
        val open = socket
        socket = null
        reader?.interrupt()
        reader = null
        writer?.shutdownNow()
        writer = null
        if (open != null) {
            thread(name = "tv-kumanda-kapat") {
                try {
                    open.close()
                } catch (_: IOException) {
                }
            }
        }
    }

    fun key(code: Int, direction: Int = TvKeys.SHORT): Boolean =
        send(ProtoWriter().message(KEY_INJECT) { number(1, code).number(2, direction) }.toByteArray())

    // Yazı, televizyonda seçili yazı alanına imlecin olduğu yere eklenir.
    fun text(value: String): Boolean {
        if (value.isEmpty()) return false
        val length = value.length
        return send(
            ProtoWriter().message(IME_BATCH_EDIT) {
                number(1, imeCounter)
                number(2, fieldCounter)
                message(3) {
                    number(1, 1)
                    message(2) { number(1, length).number(2, length).text(3, value) }
                }
            }.toByteArray(),
        )
    }

    // Uygulama bağlantısı: televizyonda o adresi açan uygulama başlar (YouTube, Netflix, koprutv://...).
    fun launch(link: String): Boolean =
        send(ProtoWriter().message(APP_LINK) { text(1, link) }.toByteArray())

    private fun send(message: ByteArray): Boolean {
        val open = socket ?: return false
        val queue = writer ?: return false
        if (!connected) return false
        return try {
            queue.execute {
                try {
                    synchronized(open) { ProtoFrames.write(open.outputStream, message) }
                } catch (_: IOException) {
                    // Okuyan taraf kopmayı fark edip yeniden bağlanır.
                }
            }
            true
        } catch (_: RejectedExecutionException) {
            false
        }
    }

    private fun loop() {
        var delay = FIRST_RETRY_MS
        var refusals = 0
        while (running) {
            listener.onRemoteState(State.CONNECTING)
            sawConfigure = false
            var handshaken = false
            var refused = false
            var changed = false
            try {
                val open = TvTls.connect(identity, host, port, pin)
                handshaken = true
                if (!running) {
                    open.close()
                    return
                }
                open.soTimeout = IDLE_TIMEOUT_MS
                socket = open
                writer = Executors.newSingleThreadExecutor()
                session(open)
            } catch (_: TvTls.CertificateChangedException) {
                // Kayıtlı televizyonun sertifikası değil: tuş ve yazı gönderilmez, kullanıcı yeniden eşleşmeli.
                changed = true
            } catch (_: TvTls.HandshakeException) {
                refused = true
            } catch (_: SSLException) {
                // TLS hatası televizyon ilk iletisini göndermeden geldiyse bu sertifika tanınmıyor demektir.
                refused = !sawConfigure
            } catch (_: IOException) {
                // El sıkışmadan hemen sonra atılmak da tanınmamak demektir; öncesi ulaşılamamaktır.
                refused = handshaken && !sawConfigure
            } finally {
                connected = false
                writer?.shutdownNow()
                writer = null
                socket?.let { open ->
                    try {
                        open.close()
                    } catch (_: IOException) {
                    }
                }
                socket = null
            }
            if (!running) return
            if (changed) {
                running = false
                listener.onRemoteState(State.CERTIFICATE_CHANGED)
                return
            }
            if (sawConfigure) delay = FIRST_RETRY_MS
            refusals = if (refused) refusals + 1 else 0
            // Televizyon yeniden başlarken de bir kez böyle olabilir: iki kez üst üste olursa eşleşme istenir.
            if (refusals >= 2) {
                running = false
                listener.onRemoteState(State.NEEDS_PAIRING)
                return
            }
            listener.onRemoteState(State.UNREACHABLE)
            try {
                Thread.sleep(if (refused) FIRST_RETRY_MS else delay)
            } catch (_: InterruptedException) {
                return
            }
            if (!refused) delay = (delay * 2).coerceAtMost(MAX_RETRY_MS)
        }
    }

    @Volatile private var sawConfigure = false

    private fun session(open: SSLSocket) {
        val input = open.inputStream
        while (running) {
            // Televizyon 5 saniyede bir yoklar; 16 saniye ses gelmezse okuma zaman aşımıyla biter, yeniden bağlanılır.
            handle(ProtoFields.parse(ProtoFrames.read(input)), open)
        }
    }

    private fun handle(message: ProtoFields, open: SSLSocket) {
        val reply: ByteArray? = when {
            message.has(CONFIGURE) -> {
                sawConfigure = true
                val supported = message.message(CONFIGURE)?.number(1) ?: 0L
                features = (FEATURES.toLong() and supported).toInt()
                ProtoWriter().message(CONFIGURE) {
                    number(1, features)
                    message(2) {
                        number(3, 1)
                        text(4, "1")
                        text(5, "atvremote")
                        text(6, "1.0.0")
                    }
                }.toByteArray()
            }
            message.has(SET_ACTIVE) -> ProtoWriter().message(SET_ACTIVE) { number(1, features) }.toByteArray()
            message.has(PING_REQUEST) -> {
                val value = message.message(PING_REQUEST)?.number(1) ?: 0L
                ProtoWriter().message(PING_RESPONSE) { number(1, value) }.toByteArray()
            }
            message.has(START) -> {
                on = message.message(START)?.number(1) == 1L
                if (!connected) {
                    connected = true
                    learnCertificate(open)
                    listener.onRemoteState(State.CONNECTED)
                }
                publish()
                null
            }
            message.has(IME_KEY_INJECT) -> {
                val inject = message.message(IME_KEY_INJECT)
                val info = inject?.message(1)
                app = info?.text(12).orEmpty()
                imeCounter = info?.number(1)?.toInt() ?: 0
                fieldCounter = inject?.message(2)?.number(1)?.toInt() ?: 0
                hasImeCounter = imeCounter != 0
                hasFieldCounter = fieldCounter != 0
                publish()
                null
            }
            message.has(IME_SHOW_REQUEST) -> {
                message.message(IME_SHOW_REQUEST)?.message(2)?.let {
                    fieldCounter = it.number(1).toInt()
                    hasFieldCounter = true
                }
                null
            }
            message.has(IME_BATCH_EDIT) -> {
                val edit = message.message(IME_BATCH_EDIT)
                if (edit != null) {
                    if (!hasImeCounter) imeCounter = edit.number(1).toInt()
                    if (!hasFieldCounter) fieldCounter = edit.number(2).toInt()
                }
                null
            }
            message.has(SET_VOLUME) -> {
                val level = message.message(SET_VOLUME)
                if (level != null) {
                    volumeMax = level.number(6).toInt()
                    volume = level.number(7).toInt()
                    muted = level.number(8) == 1L
                    publish()
                }
                null
            }
            else -> null
        }
        if (reply != null) synchronized(open) { ProtoFrames.write(open.outputStream, reply) }
    }

    private fun publish() = listener.onRemoteInfo(Info(on, app, volume, volumeMax, muted))

    // Televizyon bu telefonu tanıdı ve oturum başladı: parmak izi henüz bilinmiyorsa bu sertifikanınki saklanır.
    // Bu oturumdaki yeniden bağlanmalar da artık ona göre doğrulanır.
    private fun learnCertificate(open: SSLSocket) {
        if (pin != null) return
        val certificate = open.session.peerCertificates.firstOrNull() as? X509Certificate ?: return
        val fingerprint = fingerprintOf(certificate)
        pin = fingerprint
        listener.onRemoteCertificate(fingerprint)
    }

    companion object {
        // PING 1 | KEY 2 | IME 4 | POWER 32 | VOLUME 64 | APP_LINK 512.
        const val FEATURES = 615
        private const val CONFIGURE = 1
        private const val SET_ACTIVE = 2
        private const val PING_REQUEST = 8
        private const val PING_RESPONSE = 9
        private const val KEY_INJECT = 10
        private const val IME_KEY_INJECT = 20
        private const val IME_BATCH_EDIT = 21
        private const val IME_SHOW_REQUEST = 22
        private const val START = 40
        private const val SET_VOLUME = 50
        private const val APP_LINK = 90
        private const val IDLE_TIMEOUT_MS = 16_000
        private const val FIRST_RETRY_MS = 1000L
        private const val MAX_RETRY_MS = 10_000L
    }
}
