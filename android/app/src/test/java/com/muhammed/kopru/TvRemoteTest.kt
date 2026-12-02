package com.muhammed.kopru

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.math.BigInteger
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.security.interfaces.RSAPublicKey
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager
import kotlin.concurrent.thread

// Kumanda protokolünü masaüstü JVM'de sahte bir televizyonla dener: gerçek TLS, istemci sertifikası, eşleşme kodu.
class TvRemoteTest {

    @Test
    fun protoRoundTrip() {
        val bytes = ProtoWriter()
            .number(1, 2)
            .number(2, 200)
            .number(3, -1)
            .message(10) { text(1, "atvremote").text(2, "Köprü") }
            .message(20) {
                message(1) { number(1, 3).number(2, 6) }
                message(1) { number(1, 1).number(2, 4) }
            }
            .toByteArray()
        val parsed = ProtoFields.parse(bytes)
        assertEquals(2L, parsed.number(1))
        assertEquals(200L, parsed.number(2))
        assertEquals(-1L, parsed.number(3))
        assertEquals("atvremote", parsed.message(10)!!.text(1))
        assertEquals("Köprü", parsed.message(10)!!.text(2))
        val encodings = parsed.message(20)!!.messages(1)
        assertEquals(2, encodings.size)
        assertEquals(6L, encodings[0].number(2))
        // Sabit bayt dizisi: polo OuterMessage{protocol_version=2, status=200}.
        assertArrayEquals(byteArrayOf(0x08, 0x02, 0x10, 0xC8.toByte(), 0x01), ProtoWriter().number(1, 2).number(2, 200).toByteArray())
    }

    @Test
    fun framesRoundTrip() {
        val out = ByteArrayOutputStream()
        val big = ByteArray(300) { it.toByte() }
        ProtoFrames.write(out, byteArrayOf(1, 2, 3))
        ProtoFrames.write(out, big)
        val input = ByteArrayInputStream(out.toByteArray())
        assertArrayEquals(byteArrayOf(1, 2, 3), ProtoFrames.read(input))
        assertArrayEquals(big, ProtoFrames.read(input))
        // 300 iki baytlık varint: 0xAC 0x02.
        assertEquals(0xAC.toByte(), out.toByteArray()[4])
        assertEquals(0x02.toByte(), out.toByteArray()[5])
    }

    @Test
    fun secretUsesUnsignedIntegers() {
        val modulus = BigInteger("C0FFEE", 16)
        assertArrayEquals(byteArrayOf(0xC0.toByte(), 0xFF.toByte(), 0xEE.toByte()), TvPairing.unsigned(modulus))
        assertArrayEquals(byteArrayOf(1, 0, 1), TvPairing.unsigned(BigInteger.valueOf(65537)))
        val expected = MessageDigest.getInstance("SHA-256").run {
            update(byteArrayOf(0xC0.toByte(), 0xFF.toByte(), 0xEE.toByte()))
            update(byteArrayOf(1, 0, 1))
            update(byteArrayOf(0x7F))
            update(byteArrayOf(3))
            update(byteArrayOf(0xAB.toByte(), 0xCD.toByte()))
            digest()
        }
        val actual = TvPairing.secret(modulus, BigInteger.valueOf(65537), BigInteger.valueOf(0x7F), BigInteger.valueOf(3), "00ABCD")
        assertArrayEquals(expected, actual)
        assertTrue(TvPairing.isValidCode("4f2A9c"))
        assertTrue(!TvPairing.isValidCode("4F2A9G"))
    }

    @Test
    fun pairsWithFakeTv() {
        val server = FakeTv()
        val codes = ArrayBlockingQueue<String>(1)
        val secretOk = ArrayBlockingQueue<Boolean>(1)
        val listener = server.listen()
        thread {
            listener.accept().use { socket ->
                socket as SSLSocket
                socket.startHandshake()
                val input = socket.inputStream
                val output = socket.outputStream
                fun reply(build: ProtoWriter.() -> Unit) =
                    ProtoFrames.write(output, ProtoWriter().number(1, 2).number(2, 200).apply(build).toByteArray())
                val request = ProtoFields.parse(ProtoFrames.read(input))
                assertEquals("atvremote", request.message(10)!!.text(1))
                reply { message(11) { text(1, "Sahte TV") } }
                val options = ProtoFields.parse(ProtoFrames.read(input)).message(20)!!
                assertEquals(3L, options.messages(1).single().number(1))
                reply { message(20) { message(2) { number(1, 3).number(2, 6) } } }
                val configuration = ProtoFields.parse(ProtoFrames.read(input)).message(30)!!
                assertEquals(1L, configuration.number(2))
                reply { message(31) {} }
                // Televizyon kodu iki sertifikadan üretir ve ekranda gösterir.
                val client = socket.session.peerCertificates.first() as X509Certificate
                val clientKey = client.publicKey as RSAPublicKey
                val serverKey = server.certificate.publicKey as RSAPublicKey
                val nonce = "B7E1"
                val hash = TvPairing.secret(clientKey.modulus, clientKey.publicExponent, serverKey.modulus, serverKey.publicExponent, "00$nonce")
                codes.put("%02X".format(hash[0].toInt() and 0xFF) + nonce)
                val secret = ProtoFields.parse(ProtoFrames.read(input)).message(40)!!.bytes(1)!!
                val ok = secret.contentEquals(hash)
                secretOk.put(ok)
                if (ok) reply { message(41) { bytes(1, secret) } } else ProtoFrames.write(output, ProtoWriter().number(1, 2).number(2, 402).toByteArray())
            }
        }
        val identity = TvIdentity.load(File.createTempFile("kimlik", ".p12").also { it.delete() })
        TvPairing(identity, "127.0.0.1", "Köprü (test)", listener.localPort).use { pairing ->
            pairing.start()
            val code = codes.poll(10, TimeUnit.SECONDS)!!
            // İlk iki harfi yanlış kod televizyona gitmeden reddedilir.
            val wrongFirst = "%02X".format((code.substring(0, 2).toInt(16) + 1) and 0xFF) + code.substring(2)
            assertEquals(TvPairing.Result.WRONG_CODE, pairing.finish(wrongFirst))
            assertEquals(TvPairing.Result.PAIRED, pairing.finish(code.lowercase()))
        }
        assertEquals(true, secretOk.poll(5, TimeUnit.SECONDS))
        listener.close()
    }

    @Test
    fun remoteSessionAnswersAndSends() {
        val server = FakeTv()
        val listener = server.listen()
        val received = ArrayBlockingQueue<ProtoFields>(16)
        val states = ArrayBlockingQueue<TvRemote.State>(16)
        val infos = ArrayBlockingQueue<TvRemote.Info>(16)
        val certificates = ArrayBlockingQueue<String>(4)
        thread {
            listener.accept().use { socket ->
                socket as SSLSocket
                socket.startHandshake()
                val input = socket.inputStream
                val output = socket.outputStream
                fun send(build: ProtoWriter.() -> Unit) = ProtoFrames.write(output, ProtoWriter().apply(build).toByteArray())
                send { message(1) { number(1, 1023).message(2) { text(1, "Sahte").text(2, "Test") } } }
                received.put(ProtoFields.parse(ProtoFrames.read(input)))
                send { message(2) { number(1, 615) } }
                received.put(ProtoFields.parse(ProtoFrames.read(input)))
                send { message(40) { flag(1, true) } }
                send { message(50) { number(6, 100).number(7, 12).flag(8, false) } }
                send { message(20) { message(1) { number(1, 5).text(12, "com.google.android.youtube.tv") }.message(2) { number(1, 9) } } }
                send { message(8) { number(1, 7) } }
                // Ping yanıtı, sonra istemcinin tuşu, yazısı ve uygulama bağlantısı.
                repeat(4) { received.put(ProtoFields.parse(ProtoFrames.read(input))) }
            }
        }
        val identity = TvIdentity.load(File.createTempFile("kimlik", ".p12").also { it.delete() })
        val remote = TvRemote(
            identity,
            "127.0.0.1",
            object : TvRemote.Listener {
                override fun onRemoteState(state: TvRemote.State) {
                    states.put(state)
                }

                override fun onRemoteInfo(info: TvRemote.Info) {
                    infos.put(info)
                }

                override fun onRemoteCertificate(fingerprint: String) {
                    certificates.put(fingerprint)
                }
            },
            listener.localPort,
        )
        remote.start()
        try {
            val configure = received.poll(10, TimeUnit.SECONDS)!!.message(1)!!
            assertEquals(615L, configure.number(1))
            assertEquals("atvremote", configure.message(2)!!.text(5))
            assertEquals(615L, received.poll(5, TimeUnit.SECONDS)!!.message(2)!!.number(1))
            var state: TvRemote.State?
            do {
                state = states.poll(5, TimeUnit.SECONDS)
            } while (state != null && state != TvRemote.State.CONNECTED)
            assertEquals(TvRemote.State.CONNECTED, state)
            // Parmak izi bilinmeyen televizyonun sertifikası ilk başarılı bağlantıda bildirilir (saklanmak üzere).
            assertEquals(fingerprintOf(server.certificate), certificates.poll(5, TimeUnit.SECONDS))
            assertEquals(7L, received.poll(5, TimeUnit.SECONDS)!!.message(9)!!.number(1))
            var last: TvRemote.Info? = null
            while (true) last = infos.poll(500, TimeUnit.MILLISECONDS) ?: break
            assertEquals(12, last!!.volume)
            assertEquals("com.google.android.youtube.tv", last.app)
            assertTrue(last.on)

            assertTrue(remote.key(TvKeys.UP))
            val key = received.poll(5, TimeUnit.SECONDS)!!.message(10)!!
            assertEquals(19L, key.number(1))
            assertEquals(3L, key.number(2))
            assertTrue(remote.text("abc"))
            val edit = received.poll(5, TimeUnit.SECONDS)!!.message(21)!!
            assertEquals(5L, edit.number(1))
            assertEquals(9L, edit.number(2))
            assertEquals("abc", edit.message(3)!!.message(2)!!.text(3))
            assertEquals(3L, edit.message(3)!!.message(2)!!.number(1))
            assertTrue(remote.launch("koprutv://share"))
            assertEquals("koprutv://share", received.poll(5, TimeUnit.SECONDS)!!.message(90)!!.text(1))
        } finally {
            remote.stop()
            listener.close()
        }
    }

    @Test
    fun rejectedCertificateAsksForPairing() {
        val server = FakeTv(rejectClients = true)
        val listener = server.listen()
        thread {
            repeat(3) {
                try {
                    listener.accept().use { socket ->
                        (socket as SSLSocket).startHandshake()
                        socket.inputStream.read()
                    }
                } catch (_: Exception) {
                }
            }
        }
        val states = ArrayBlockingQueue<TvRemote.State>(16)
        val identity = TvIdentity.load(File.createTempFile("kimlik", ".p12").also { it.delete() })
        val remote = TvRemote(identity, "127.0.0.1", stateListener(states), listener.localPort)
        remote.start()
        try {
            assertEquals(TvRemote.State.NEEDS_PAIRING, waitFor(states, TvRemote.State.NEEDS_PAIRING, TvRemote.State.CONNECTED))
        } finally {
            remote.stop()
            listener.close()
        }
    }

    @Test
    fun changedCertificateIsRefused() {
        val server = FakeTv()
        val listener = server.listen()
        thread {
            try {
                listener.accept().use { socket ->
                    (socket as SSLSocket).startHandshake()
                    socket.inputStream.read()
                }
            } catch (_: Exception) {
            }
        }
        val states = ArrayBlockingQueue<TvRemote.State>(16)
        val identity = TvIdentity.load(File.createTempFile("kimlik", ".p12").also { it.delete() })
        // Kayıtlı parmak izi başka bir televizyonun: bu adresteki cihaza tuş gönderilmez.
        val saved = fingerprintOf(FakeTv().certificate)
        val remote = TvRemote(identity, "127.0.0.1", stateListener(states), listener.localPort, saved)
        remote.start()
        try {
            assertEquals(
                TvRemote.State.CERTIFICATE_CHANGED,
                waitFor(states, TvRemote.State.CERTIFICATE_CHANGED, TvRemote.State.CONNECTED, TvRemote.State.NEEDS_PAIRING),
            )
            assertTrue(!remote.key(TvKeys.UP))
        } finally {
            remote.stop()
            listener.close()
        }
    }

    @Test
    fun closedPortIsUnreachable() {
        val port = java.net.ServerSocket(0).use { it.localPort }
        val states = ArrayBlockingQueue<TvRemote.State>(16)
        val identity = TvIdentity.load(File.createTempFile("kimlik", ".p12").also { it.delete() })
        val remote = TvRemote(identity, "127.0.0.1", stateListener(states), port)
        remote.start()
        try {
            assertEquals(TvRemote.State.UNREACHABLE, waitFor(states, TvRemote.State.UNREACHABLE, TvRemote.State.NEEDS_PAIRING))
        } finally {
            remote.stop()
        }
    }

    private fun stateListener(states: ArrayBlockingQueue<TvRemote.State>) = object : TvRemote.Listener {
        override fun onRemoteState(state: TvRemote.State) {
            states.offer(state)
        }

        override fun onRemoteInfo(info: TvRemote.Info) = Unit
    }

    // Beklenen ya da onunla yarışan durumlardan ilk gelen.
    private fun waitFor(states: ArrayBlockingQueue<TvRemote.State>, vararg wanted: TvRemote.State): TvRemote.State? {
        while (true) {
            val state = states.poll(10, TimeUnit.SECONDS) ?: return null
            if (state in wanted) return state
        }
    }

    // Sahte televizyon: kendi RSA sertifikası, istemci sertifikasını ister; eşleşmemiş televizyon gibi reddedebilir.
    private class FakeTv(private val rejectClients: Boolean = false) {
        val certificate: X509Certificate
        private val context: SSLContext

        init {
            val pair = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
            certificate = SelfSignedCertificate.create(pair, "Sahte TV")
            val password = "x".toCharArray()
            val store = KeyStore.getInstance("PKCS12").apply {
                load(null, null)
                setKeyEntry("tv", pair.private, password, arrayOf(certificate))
            }
            val keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply { init(store, password) }
            context = SSLContext.getInstance("TLS")
            context.init(keys.keyManagers, arrayOf(Clients(rejectClients)), null)
        }

        fun listen(): SSLServerSocket =
            (context.serverSocketFactory.createServerSocket(0) as SSLServerSocket).apply { needClientAuth = true }

        private class Clients(private val reject: Boolean) : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                if (reject) throw java.security.cert.CertificateException("Tanınmayan istemci")
            }

            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit

            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }
    }
}
