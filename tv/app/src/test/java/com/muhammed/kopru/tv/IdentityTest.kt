package com.muhammed.kopru.tv

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Test
import java.io.DataInputStream
import java.nio.file.Files
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.security.interfaces.RSAPublicKey
import java.util.Base64
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager
import kotlin.concurrent.thread

// Bilgisayardaki Java'da çalışır: sertifika üretimi ve televizyonun TLS sunucusu gerçekten el sıkışıyor mu.
class IdentityTest {

    @Test
    fun rsaCertificateIsValid() {
        val pair = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val certificate = SelfSignedCertificate.create(pair, "Kopru")
        certificate.verify(pair.public)
        certificate.checkValidity()
        assertEquals("CN=Kopru", certificate.subjectX500Principal.name)
        assertEquals((pair.public as RSAPublicKey).modulus, (certificate.publicKey as RSAPublicKey).modulus)
        assertEquals("SHA256withRSA", certificate.sigAlgName)
    }

    @Test
    fun ecCertificateIsValid() {
        val pair = KeyPairGenerator.getInstance("EC").apply { initialize(256) }.generateKeyPair()
        val certificate = SelfSignedCertificate.create(pair, "Köprü TV")
        certificate.verify(pair.public)
        assertEquals("CN=Köprü TV", certificate.subjectX500Principal.name)
        assertArrayEquals(pair.public.encoded, certificate.publicKey.encoded)
    }

    @Test
    fun serverHandshakesAndKeepsItsIdentity() {
        val directory = Files.createTempDirectory("kopru-tv").toFile()
        try {
            val identity = Identity.load(directory)
            val first = fingerprintOfServer(identity)
            val second = fingerprintOfServer(Identity.load(directory))
            assertArrayEquals("Kimlik yeniden yüklenince aynı kalmalı", first, second)
            // Eşleşmede kullanılan kısa parmak izi, TLS'te görülen sertifikanınki olmalı.
            assertEquals(Base64.getUrlEncoder().withoutPadding().encodeToString(first.copyOf(16)), identity.fingerprint)
        } finally {
            directory.deleteRecursively()
        }
    }

    private fun fingerprintOfServer(identity: Identity): ByteArray {
        identity.serverSocket(0).use { server ->
            val serving = thread {
                server.accept().use { client ->
                    val input = DataInputStream(client.getInputStream())
                    val value = input.readInt()
                    client.getOutputStream().apply {
                        write(byteArrayOf((value + 1 shr 24).toByte(), (value + 1 shr 16).toByte(), (value + 1 shr 8).toByte(), (value + 1).toByte()))
                        flush()
                    }
                }
            }
            val context = SSLContext.getInstance("TLS")
            context.init(null, arrayOf(TrustAll), null)
            (context.socketFactory.createSocket("127.0.0.1", server.localPort) as SSLSocket).use { socket ->
                socket.startHandshake()
                socket.outputStream.apply {
                    write(byteArrayOf(0, 0, 0, 41))
                    flush()
                }
                assertEquals(42, DataInputStream(socket.inputStream).readInt())
                val certificate = socket.session.peerCertificates[0] as X509Certificate
                serving.join()
                return MessageDigest.getInstance("SHA-256").digest(certificate.encoded)
            }
        }
    }

    private object TrustAll : X509TrustManager {
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit

        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }
}
