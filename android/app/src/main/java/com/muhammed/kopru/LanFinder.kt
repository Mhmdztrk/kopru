package com.muhammed.kopru

import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

// Ev ağındaki Köprü'leri bulur. Bilgisayardaki PhoneLocator.cs ile aynı olmalı.
// - find: eşleşmiş bilgisayarın adresi (DHCP) değişince parmak iziyle sorar; sadece o bilgisayar cevap verir.
// - discover: kod okutmadan eşleşmek için ağdaki bilgisayarları arar; sadece "ağda görünür ol" açık olanlar cevap verir.
// Cevaba körü körüne güvenilmez: bağlantı kurulurken sertifika yine parmak iziyle doğrulanır.
object LanFinder {
    private const val PORT = 8769
    private const val QUERY = "KOPRU-BUL 1 "
    private const val ANYONE = "*"
    private const val ANSWER = "KOPRU-BURADA 1 "
    private const val MAX_PACKET = 256
    private const val TRIES = 3
    private const val WAIT_MS = 600

    data class Found(val host: String, val port: Int, val fingerprint: String, val name: String)

    fun find(fingerprint: String): Found? = ask(fingerprint, stopAtFirst = true).firstOrNull()

    // Aynı bilgisayar birden fazla ağ kartından cevap verebilir: ilk gelen adres kalır.
    fun discover(): List<Found> = ask(ANYONE, stopAtFirst = false).distinctBy { it.fingerprint }

    private fun ask(target: String, stopAtFirst: Boolean): List<Found> {
        val found = mutableListOf<Found>()
        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = WAIT_MS
                val query = (QUERY + target).toByteArray(Charsets.UTF_8)
                val targets = broadcastAddresses()
                repeat(TRIES) {
                    for (address in targets) {
                        try {
                            socket.send(DatagramPacket(query, query.size, address, PORT))
                        } catch (_: IOException) {
                            // O ağ o an kapalı; diğerleri denenir.
                        }
                    }
                    receive(socket, target, found)
                    if (stopAtFirst && found.isNotEmpty()) return found
                }
            }
        } catch (_: IOException) {
            // Ağ yok; bulunanlar döner.
        }
        return found
    }

    // Bekleme süresi dolana kadar gelen cevapları toplar.
    private fun receive(socket: DatagramSocket, target: String, found: MutableList<Found>) {
        val buffer = ByteArray(MAX_PACKET)
        while (true) {
            val packet = DatagramPacket(buffer, buffer.size)
            try {
                socket.receive(packet)
            } catch (_: SocketTimeoutException) {
                return
            }
            val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
            if (!text.startsWith(ANSWER)) continue
            val json = try {
                JSONObject(text.substring(ANSWER.length))
            } catch (_: JSONException) {
                continue
            }
            val fingerprint = json.optString("fp")
            val port = json.optInt("port")
            val host = packet.address?.hostAddress ?: continue
            if (fingerprint.isEmpty() || port !in 1..65534) continue
            if (target != ANYONE && fingerprint != target) continue
            val name = json.optString("name").trim().take(MAX_NAME).ifEmpty { host }
            found += Found(host, port, fingerprint, name)
            if (target != ANYONE) return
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

    private const val MAX_NAME = 80
}
