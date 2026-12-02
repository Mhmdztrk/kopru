package com.muhammed.kopru

import android.util.Base64
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketAddress
import java.security.MessageDigest
import java.security.SecureRandom
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLPeerUnverifiedException
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

// Evin dışında bilgisayara Cloudflare tüneliyle ulaşılır. Tünel web trafiği taşıdığı için bağlantı WebSocket'e
// sarılır. Bilgisayarla kurulan TLS bunun içinde kaldığından Cloudflare içeriği ve anahtarı göremez.
object WebSocketTunnel {
    // Bilgisayardaki MicServer.TunnelPath ile aynı olmalı.
    private const val PATH = "/kopru"
    private const val HTTPS_PORT = 443
    private const val ACCEPT_SUFFIX = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
    private const val MAX_HEADER_BYTES = 16 * 1024
    private const val KEY_BYTES = 16

    // İnternet yavaşken kuyruk uzarsa görüntü saniyelerce gecikir. Kuyruk kısa olunca kamera sadece son kareyi gönderir.
    private const val SEND_BUFFER_BYTES = 64 * 1024

    // Dönen soket bilgisayara giden düz bir akış gibi kullanılır.
    // Cloudflare'in sertifikası telefonun kendi güven listesiyle doğrulanır.
    fun open(host: String, timeoutMs: Int): Socket {
        val raw = Socket()
        try {
            raw.tcpNoDelay = true
            raw.sendBufferSize = SEND_BUFFER_BYTES
            raw.connect(InetSocketAddress(host, HTTPS_PORT), timeoutMs)
            val tls = (SSLSocketFactory.getDefault() as SSLSocketFactory)
                .createSocket(raw, host, HTTPS_PORT, true) as SSLSocket
            tls.soTimeout = timeoutMs
            tls.startHandshake()
            if (!HttpsURLConnection.getDefaultHostnameVerifier().verify(host, tls.session)) {
                throw SSLPeerUnverifiedException("Sertifika $host adresine ait değil")
            }

            val input = BufferedInputStream(tls.inputStream)
            upgrade(host, input, tls.outputStream)
            return TunnelSocket(tls, input)
        } catch (e: IOException) {
            raw.close()
            throw e
        }
    }

    private fun upgrade(host: String, input: InputStream, output: OutputStream) {
        val key = encode(ByteArray(KEY_BYTES).also { SecureRandom().nextBytes(it) })
        val request = "GET $PATH HTTP/1.1\r\nHost: $host\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: $key\r\nSec-WebSocket-Version: 13\r\n\r\n"
        output.write(request.toByteArray(Charsets.US_ASCII))
        output.flush()

        val lines = readHeader(input)
        // Bilgisayar kapalıysa Cloudflare burada hata sayfası döner.
        if (lines.first().split(' ').getOrNull(1) != "101") throw IOException("Tünel yanıtı: ${lines.first()}")

        val digest = MessageDigest.getInstance("SHA-1").digest((key + ACCEPT_SUFFIX).toByteArray(Charsets.US_ASCII))
        val accept = lines.firstOrNull { it.startsWith("sec-websocket-accept:", ignoreCase = true) }
            ?.substringAfter(':')?.trim()
        if (accept != encode(digest)) throw IOException("Tünel yanıtı geçersiz")
    }

    private fun readHeader(input: InputStream): List<String> {
        val bytes = ByteArrayOutputStream()
        while (true) {
            val value = input.read()
            if (value < 0) throw EOFException("Tünel kapandı")
            bytes.write(value)
            if (bytes.size() > MAX_HEADER_BYTES) throw IOException("Tünel yanıtı çok uzun")
            val text = bytes.toString("ISO-8859-1")
            if (text.endsWith("\r\n\r\n")) return text.trimEnd().split("\r\n")
        }
    }

    private fun encode(bytes: ByteArray) = Base64.encodeToString(bytes, Base64.NO_WRAP)
}

private const val OP_BINARY = 2
private const val OP_CLOSE = 8
private const val OP_PING = 9
private const val OP_PONG = 10
private const val MASK_BYTES = 4
private const val LENGTH_16 = 126
private const val LENGTH_64 = 127

// RFC 6455: denetim çerçevesi (kapatma, yoklama) en çok 125 bayt. Veri çerçevesi bellekte tutulmaz, akarak okunur;
// yine de bilgisayarın göndermeyeceği kadar büyük uzunluk bozuk bağlantı sayılır.
private const val MAX_CONTROL_BYTES = 125
private const val MAX_PAYLOAD_BYTES = 64L * 1024 * 1024

// TLS kütüphanesi Socket bekliyor: WebSocket ona soket gibi gösterilir.
private class TunnelSocket(private val carrier: SSLSocket, source: InputStream) : Socket() {
    private val output = FrameOutput(carrier.outputStream)
    private val input = FrameInput(source, output)

    override fun getInputStream(): InputStream = input
    override fun getOutputStream(): OutputStream = output
    override fun getSoTimeout(): Int = carrier.soTimeout
    override fun setSoTimeout(timeout: Int) {
        carrier.soTimeout = timeout
    }

    override fun close() = carrier.close()
    override fun isClosed(): Boolean = carrier.isClosed
    override fun isConnected(): Boolean = true
    override fun isBound(): Boolean = true
    override fun getInetAddress(): InetAddress? = carrier.inetAddress
    override fun getLocalAddress(): InetAddress? = carrier.localAddress
    override fun getPort(): Int = carrier.port
    override fun getLocalPort(): Int = carrier.localPort
    override fun getRemoteSocketAddress(): SocketAddress? = carrier.remoteSocketAddress
    override fun getLocalSocketAddress(): SocketAddress? = carrier.localSocketAddress
    override fun shutdownInput() = Unit
    override fun shutdownOutput() = Unit
    override fun isInputShutdown(): Boolean = false
    override fun isOutputShutdown(): Boolean = false
    override fun setTcpNoDelay(on: Boolean) = Unit
    override fun getTcpNoDelay(): Boolean = true
}

// Telefondan giden çerçeveler maskelenmek zorunda (RFC 6455).
private class FrameOutput(private val output: OutputStream) : OutputStream() {
    private val random = SecureRandom()

    override fun write(value: Int) = write(byteArrayOf(value.toByte()), 0, 1)

    override fun write(data: ByteArray, offset: Int, length: Int) = send(OP_BINARY, data, offset, length)

    override fun flush() = synchronized(this) { output.flush() }

    fun send(opcode: Int, data: ByteArray, offset: Int, length: Int) {
        val lengthBytes = when {
            length < LENGTH_16 -> 0
            length <= 0xFFFF -> 2
            else -> 8
        }
        val maskAt = 2 + lengthBytes
        val frame = ByteArray(maskAt + MASK_BYTES + length)
        frame[0] = (0x80 or opcode).toByte()
        frame[1] = (0x80 or when (lengthBytes) {
            0 -> length
            2 -> LENGTH_16
            else -> LENGTH_64
        }).toByte()
        for (i in 0 until lengthBytes) {
            val shift = 8 * (lengthBytes - 1 - i)
            frame[2 + i] = if (shift < Int.SIZE_BITS) (length ushr shift).toByte() else 0
        }

        val mask = ByteArray(MASK_BYTES).also { random.nextBytes(it) }
        mask.copyInto(frame, maskAt)
        val bodyAt = maskAt + MASK_BYTES
        for (i in 0 until length) {
            frame[bodyAt + i] = (data[offset + i].toInt() xor mask[i % MASK_BYTES].toInt()).toByte()
        }

        synchronized(this) {
            output.write(frame)
            output.flush()
        }
    }
}

// Okuma zaman aşımına uğrayıp tekrar çağrılabilir: yarım kalan çerçevenin okunan kısmı kaybolmaz.
private class FrameInput(private val source: InputStream, private val output: FrameOutput) : InputStream() {
    private val header = ByteArray(10)
    private var headerFilled = 0
    private var payloadLeft = 0L
    private var control: ByteArray? = null
    private var controlFilled = 0
    private var controlOpcode = 0
    private var ended = false

    override fun read(): Int {
        val one = ByteArray(1)
        return if (read(one, 0, 1) < 0) -1 else one[0].toInt() and 0xFF
    }

    override fun read(target: ByteArray, offset: Int, length: Int): Int {
        if (length == 0) return 0
        while (payloadLeft == 0L) {
            if (ended || !readFrameStart()) return -1
        }
        val count = source.read(target, offset, minOf(length.toLong(), payloadLeft).toInt())
        if (count < 0) return -1
        payloadLeft -= count
        return count
    }

    private fun headerSize(): Int {
        if (headerFilled < 2) return 2
        return when (header[1].toInt() and 0x7F) {
            LENGTH_16 -> 4
            LENGTH_64 -> 10
            else -> 2
        }
    }

    // Sıradaki çerçevenin başını okur. Bağlantı bittiyse false döner.
    private fun readFrameStart(): Boolean {
        if (control == null) {
            while (headerFilled < headerSize()) {
                val value = source.read()
                if (value < 0) return false
                header[headerFilled++] = value.toByte()
            }
            headerFilled = 0
            if (header[1].toInt() and 0x80 != 0) throw IOException("Sunucu çerçevesi maskeli olamaz")

            val opcode = header[0].toInt() and 0x0F
            val size = payloadSize()
            if (opcode < OP_CLOSE) {
                if (size > MAX_PAYLOAD_BYTES) throw IOException("Tünel çerçevesi çok büyük")
                payloadLeft = size
                return true
            }
            if (size > MAX_CONTROL_BYTES) throw IOException("Geçersiz denetim çerçevesi")
            control = ByteArray(size.toInt())
            controlFilled = 0
            controlOpcode = opcode
        }

        val body = control ?: return false
        while (controlFilled < body.size) {
            val count = source.read(body, controlFilled, body.size - controlFilled)
            if (count < 0) return false
            controlFilled += count
        }
        control = null

        if (controlOpcode == OP_PING) output.send(OP_PONG, body, 0, body.size)
        if (controlOpcode == OP_CLOSE) ended = true
        return !ended
    }

    private fun payloadSize(): Long {
        val short = header[1].toInt() and 0x7F
        if (short < LENGTH_16) return short.toLong()
        var size = 0L
        for (i in 2 until if (short == LENGTH_16) 4 else 10) {
            size = size shl 8 or (header[i].toLong() and 0xFF)
        }
        if (size < 0) throw IOException("Geçersiz çerçeve uzunluğu")
        return size
    }
}
