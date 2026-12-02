package com.muhammed.kopru

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

// docs/eslesme.md'deki test değerleri: bilgisayar ve Köprü TV de aynı sonuçları vermeli.
class PairCheckTest {
    private val fpServer = "Yl3Ohl44CAAmoQOiCQkpFA"
    private val fpClient = "_HizLimeZhaS-9zAvlRzOA"
    private val nonceClient = "q5n2bWm9V0xT3rKfYc8pLA"
    private val nonceServer = "Z7uJ1eR4sG0hW2dQ6vN8kB"

    @Test
    fun commitMatchesDocument() {
        assertEquals("89cd5e5925e36ec434c6875f3d338614113921ab50aba7f17b8f9fec37582c46", PairCheck.commit(nonceClient))
    }

    @Test
    fun phoneNumberMatchesDocument() {
        assertEquals("928 206", PairCheck.number(fpServer, "", nonceClient, nonceServer))
    }

    @Test
    fun computerNumberMatchesDocument() {
        assertEquals("327 095", PairCheck.number(fpServer, fpClient, nonceClient, nonceServer))
    }

    @Test
    fun otherCertificateChangesNumber() {
        assertNotEquals("928 206", PairCheck.number(fpClient, "", nonceClient, nonceServer))
    }

    @Test
    fun newNonceHasExpectedShape() {
        val first = PairCheck.newNonce()
        assertEquals(22, first.length)
        assertTrue(PairCheck.isValidNonce(first))
        assertNotEquals(first, PairCheck.newNonce())
        assertEquals(64, PairCheck.commit(first).length)
    }

    @Test
    fun rejectsBadNonces() {
        assertTrue(PairCheck.isValidNonce(nonceServer))
        assertFalse(PairCheck.isValidNonce("kisa"))
        assertFalse(PairCheck.isValidNonce("a".repeat(65)))
        assertFalse(PairCheck.isValidNonce("Z7uJ1eR4sG0hW2dQ6vN8k+"))
        assertFalse(PairCheck.isValidNonce("Z7uJ1eR4sG0hW2dQ6vN8k B"))
        assertFalse(PairCheck.isValidNonce("Z7uJ1eR4sG0hW2dQ6vN8kB|"))
    }
}
