package com.muhammed.kopru.tv

import android.util.Base64
import java.io.File
import java.io.IOException
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.util.Locale
import java.security.spec.ECGenParameterSpec
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket

// Televizyonun TLS kimliği: bir kez üretilen EC anahtarı ve kendi imzalı sertifikası. Uygulamanın kendi klasöründe
// PKCS12 dosyasında durur. Telefon ve bilgisayar eşleşirken bu sertifikanın parmak izini kaydeder, sonra sadece ona
// güvenir. Dosya silinirse yeni kimlik üretilir ve cihazların yeniden eşleşmesi gerekir.
// fingerprint: sertifikanın kısa parmak izi (telefon ve bilgisayarın sakladığı değer). Onay isteğinde iki ekranda
// görünen sayı bundan hesaplanır.
class Identity private constructor(private val context: SSLContext, val fingerprint: String) {

    fun serverSocket(port: Int): SSLServerSocket {
        val socket = context.serverSocketFactory.createServerSocket() as SSLServerSocket
        try {
            socket.reuseAddress = true
            socket.bind(InetSocketAddress(port))
        } catch (e: IOException) {
            socket.close()
            throw e
        }
        return socket
    }

    companion object {
        private const val FILE_NAME = "kimlik.p12"
        private const val ALIAS = "kopru-tv"
        private val PASSWORD = "kopru-tv".toCharArray()

        fun load(directory: File): Identity {
            val file = File(directory, FILE_NAME)
            val store = read(file) ?: create(file)
            val keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
            keys.init(store, PASSWORD)
            val context = SSLContext.getInstance("TLS")
            context.init(keys.keyManagers, null, null)
            val der = store.getCertificate(ALIAS).encoded
            val digest = MessageDigest.getInstance("SHA-256").digest(der).copyOf(16)
            val fingerprint = Base64.encodeToString(digest, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)
            return Identity(context, fingerprint)
        }

        // İki ekranda da görünen altı haneli sayı. Telefondaki Links.pairCode ve bilgisayardaki
        // ComputerPeers.VerificationCode ile aynı hesap.
        fun pairCode(fingerprint: String, nonce: String): String {
            val pair = if (fingerprint < nonce) fingerprint + nonce else nonce + fingerprint
            val hash = MessageDigest.getInstance("SHA-256").digest(pair.toByteArray(Charsets.US_ASCII))
            val number = ByteBuffer.wrap(hash, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int.toUInt() % 1_000_000u
            return String.format(Locale.ROOT, "%03d %03d", (number / 1000u).toInt(), (number % 1000u).toInt())
        }

        private fun read(file: File): KeyStore? {
            if (!file.exists()) return null
            return try {
                KeyStore.getInstance("PKCS12").apply { file.inputStream().use { load(it, PASSWORD) } }
                    .takeIf { it.isKeyEntry(ALIAS) }
            } catch (_: IOException) {
                null
            } catch (_: GeneralSecurityException) {
                null
            }
        }

        private fun create(file: File): KeyStore {
            val generator = KeyPairGenerator.getInstance("EC")
            generator.initialize(ECGenParameterSpec("secp256r1"))
            val pair = generator.generateKeyPair()
            val certificate = SelfSignedCertificate.create(pair, "Kopru TV")
            val store = KeyStore.getInstance("PKCS12")
            store.load(null, null)
            store.setKeyEntry(ALIAS, pair.private, PASSWORD, arrayOf(certificate))
            val temporary = File(file.path + ".yeni")
            temporary.outputStream().use { store.store(it, PASSWORD) }
            if (!temporary.renameTo(file)) {
                file.delete()
                temporary.renameTo(file)
            }
            return store
        }
    }
}
