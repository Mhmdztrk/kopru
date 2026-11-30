package com.muhammed.kopru

import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

// Eşleşmiş bilgisayarı ev ağında bulur. Bilgisayarın adresi (DHCP) değişince kayıtlı adrese bağlanılamaz: ağa bilgisayarın
// parmak iziyle sorulur, sadece o bilgisayar cevap verir ve yeni adresi cevabın geldiği yerdir. Cevaba körü körüne
// güvenilmez: bağlantı kurulurken sertifika yine parmak iziyle doğrulanır. Bilgisayardaki PhoneLocator.cs ile aynı olmalı.
object LanFinder {
    private const val PORT = 8769
    private const val QUERY = "KOPRU-BUL 1 "
    private const val ANSWER = "KOPRU-BURADA 1 "
    private const val MAX_PACKET = 256
    private const val TRIES = 3
    private const val WAIT_MS = 600

    data class Found(val host: String, val port: Int)

    fun find(fingerprint: String): Found? = try {
        DatagramSocket().use { socket ->
            socket.broadcast = true
            socket.soTimeout = WAIT_MS
            val query = (QUERY + fingerprint).toByteArray(Charsets.UTF_8)
            val targets = broadcastAddresses()
            repeat(TRIES) {
                for (target in targets) {
                    try {
                        socket.send(DatagramPacket(query, query.size, target, PORT))
                    } catch (_: IOException) {
                        // O ağ o an kapalı; diğerleri denenir.
                    }
                }
                receive(socket, fingerprint)?.let { return@use it }
            }
            null
        }
    } catch (_: IOException) {
        null
    }

    private fun receive(socket: DatagramSocket, fingerprint: String): Found? {
        val buffer = ByteArray(MAX_PACKET)
        while (true) {
            val packet = DatagramPacket(buffer, buffer.size)
            try {
                socket.receive(packet)
            } catch (_: SocketTimeoutException) {
                return null
            }
            val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
            if (!text.startsWith(ANSWER)) continue
            val port = try {
                val json = JSONObject(text.substring(ANSWER.length))
                if (json.getString("fp") != fingerprint) continue
                json.getInt("port")
            } catch (_: JSONException) {
                continue
            }
            val host = packet.address?.hostAddress ?: continue
            if (port in 1..65534) return Found(host, port)
        }
    }

    // Genel yayın her telefonda her ağa çıkmaz: Wi-Fi'ın kendi yayın adresine de gönderilir.
    private fun broadcastAddresses(): List<InetAddress> {
        val addresses = mutableListOf(InetAddress.getByName("255.255.255.255"))
        try {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
                .filter { it.isUp && !it.isLoopback }
                .flatMap { it.interfaceAddresses }
                .mapNotNull { it.broadcast }
                .forEach { if (it !in addresses) addresses += it }
        } catch (_: IOException) {
            // Ağ kartları okunamadı; genel yayın yine gider.
        }
        return addresses
    }
}
