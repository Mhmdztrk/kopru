package com.muhammed.kopru.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress

class NetworkRulesTest {
    private fun address(text: String) = InetAddress.getByName(text)

    @Test
    fun acceptsHomeNetworks() {
        for (text in listOf("192.168.1.14", "10.0.0.5", "172.16.0.1", "172.31.255.254", "169.254.10.20", "fe80::1", "fd12:3456::1", "fc00::1")) {
            assertTrue(text, NetworkRules.isHomeNetwork(address(text)))
        }
    }

    @Test
    fun rejectsOtherAddresses() {
        for (text in listOf("127.0.0.1", "::1", "8.8.8.8", "172.32.0.1", "100.64.0.1", "2001:db8::1", "fec0::1", "0.0.0.0")) {
            assertFalse(text, NetworkRules.isHomeNetwork(address(text)))
        }
    }

    @Test
    fun rejectsTheTelevisionItself() {
        assertFalse(NetworkRules.isAllowed(address("127.0.0.1"), null))
        assertFalse(NetworkRules.isAllowed(address("10.123.45.66"), address("10.123.45.66")))
        assertTrue(NetworkRules.isAllowed(address("10.123.45.67"), address("10.123.45.66")))
    }

    @Test
    fun limitsConnectionsPerSource() {
        val source = address("192.168.50.7")
        repeat(4) { assertTrue(NetworkRules.enter(source)) }
        assertFalse(NetworkRules.enter(source))
        assertTrue(NetworkRules.enter(address("192.168.50.8")))
        NetworkRules.leave(source)
        assertTrue(NetworkRules.enter(source))
        repeat(4) { NetworkRules.leave(source) }
        NetworkRules.leave(address("192.168.50.8"))
    }
}
