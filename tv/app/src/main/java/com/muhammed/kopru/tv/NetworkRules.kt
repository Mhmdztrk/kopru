package com.muhammed.kopru.tv

import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketException

// Köprü TV'ye kimlerin bağlanabileceği. Sadece ev ağındaki başka cihazlar: televizyonun kendisinden (geri döngü ya da
// kendi adresleri, yani televizyondaki başka bir uygulama ya da bir tünel) ve ev ağı dışından gelen bağlantılar daha
// selamı okunmadan kapanır. Aynı adresten aynı anda en çok 4 bağlantı açılabilir.
object NetworkRules {
    private const val PER_SOURCE = 4
    private val open = HashMap<InetAddress, Int>()

    fun isAllowed(remote: InetAddress, local: InetAddress?): Boolean = isHomeNetwork(remote) && !isSelf(remote, local)

    // Özel ağ (10/8, 172.16/12, 192.168/16), bağlantı-yerel (169.254/16, fe80::/10) ya da IPv6 ULA (fc00::/7).
    fun isHomeNetwork(address: InetAddress): Boolean {
        val bytes = address.address
        val v4 = when {
            bytes.size == 4 -> bytes
            isMappedV4(bytes) -> bytes.copyOfRange(12, 16)
            else -> null
        }
        if (v4 != null) {
            val first = v4[0].toInt() and 0xFF
            val second = v4[1].toInt() and 0xFF
            return first == 10 || (first == 172 && second in 16..31) || (first == 192 && second == 168) ||
                (first == 169 && second == 254)
        }
        val first = bytes[0].toInt() and 0xFF
        val second = bytes[1].toInt() and 0xFF
        return (first and 0xFE) == 0xFC || (first == 0xFE && (second and 0xC0) == 0x80)
    }

    // Bağlantı televizyonun kendisinden mi geliyor.
    private fun isSelf(remote: InetAddress, local: InetAddress?): Boolean {
        if (remote.isLoopbackAddress || remote.isAnyLocalAddress || remote == local) return true
        return try {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty().any { network ->
                network.inetAddresses.toList().any { it == remote }
            }
        } catch (_: SocketException) {
            false
        }
    }

    private fun isMappedV4(bytes: ByteArray): Boolean = bytes.size == 16 &&
        (0 until 10).all { bytes[it] == 0.toByte() } && bytes[10] == 0xFF.toByte() && bytes[11] == 0xFF.toByte()

    // Bağlantı açılırken çağrılır; adresin sınırı dolduysa false (bağlantı kapatılır, leave çağrılmaz).
    @Synchronized
    fun enter(address: InetAddress): Boolean {
        val count = open[address] ?: 0
        if (count >= PER_SOURCE) return false
        open[address] = count + 1
        return true
    }

    @Synchronized
    fun leave(address: InetAddress) {
        val count = (open[address] ?: return) - 1
        if (count <= 0) open.remove(address) else open[address] = count
    }
}
