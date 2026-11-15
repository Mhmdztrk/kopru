package com.muhammed.kopru.tv

import java.io.File
import java.io.IOException
import java.net.InetSocketAddress
import java.security.GeneralSecurityException
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.spec.ECGenParameterSpec
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket

// Televizyonun TLS kimliği: bir kez üretilen EC anahtarı ve kendi imzalı sertifikası. Uygulamanın kendi klasöründe
// PKCS12 dosyasında durur. Telefon ve bilgisayar eşleşirken bu sertifikanın parmak izini kaydeder, sonra sadece ona
// güvenir. Dosya silinirse yeni kimlik üretilir ve cihazların yeniden eşleşmesi gerekir.
class Identity private constructor(private val context: SSLContext) {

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
            return Identity(context)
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
