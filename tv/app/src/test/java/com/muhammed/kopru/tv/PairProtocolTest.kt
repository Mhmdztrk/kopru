package com.muhammed.kopru.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

// docs/eslesme.md'deki test değerleri: telefon ve bilgisayar da aynı sonuçları vermeli.
class PairProtocolTest {
    private val fpServer = "Yl3Ohl44CAAmoQOiCQkpFA"
    private val fpClient = "_HizLimeZhaS-9zAvlRzOA"
    private val nonceC = "q5n2bWm9V0xT3rKfYc8pLA"
    private val nonceS = "Z7uJ1eR4sG0hW2dQ6vN8kB"

    @Test
    fun commitMatchesDocument() {
        val commit = PairProtocol.commit(nonceC)
        assertEquals("89cd5e5925e36ec434c6875f3d338614113921ab50aba7f17b8f9fec37582c46", commit)
        assertTrue(PairProtocol.isCommit(commit))
        assertTrue(PairProtocol.matches(commit, nonceC))
        assertFalse(PairProtocol.matches(commit, nonceS))
    }

    @Test
    fun numberMatchesDocument() {
        assertEquals("928 206", PairProtocol.number(fpServer, "", nonceC, nonceS))
        assertEquals("327 095", PairProtocol.number(fpServer, fpClient, nonceC, nonceS))
    }

    @Test
    fun numberDependsOnEveryValue() {
        val base = PairProtocol.number(fpServer, "", nonceC, nonceS)
        assertNotEquals(base, PairProtocol.number("Xl3Ohl44CAAmoQOiCQkpFA", "", nonceC, nonceS))
        assertNotEquals(base, PairProtocol.number(fpServer, "", nonceS, nonceC))
    }

    @Test
    fun newNonceIsValid() {
        val first = PairProtocol.newNonce()
        assertEquals(22, first.length)
        assertTrue(PairProtocol.isNonce(first))
        assertNotEquals(first, PairProtocol.newNonce())
    }

    @Test
    fun checksValueFormats() {
        assertTrue(PairProtocol.isNonce(nonceC))
        assertFalse(PairProtocol.isNonce("kisa"))
        assertFalse(PairProtocol.isNonce("q5n2bWm9V0xT3rKfYc8pL+"))
        assertFalse(PairProtocol.isNonce("a".repeat(65)))
        assertFalse(PairProtocol.isCommit("89CD5E5925E36EC434C6875F3D338614113921AB50ABA7F17B8F9FEC37582C46"))
        assertFalse(PairProtocol.isCommit("89cd"))
    }

    @Test
    fun cleansNames() {
        assertEquals("Ali'nin telefonu", PairProtocol.cleanName("  Ali'nin    telefonu  "))
        // Kontrol (Cc), biçim (Cf) ve satır/paragraf ayırıcı (Zl, Zp) karakterler atılır.
        assertEquals("ABCD", PairProtocol.cleanName("A\u0000B‮C D "))
        assertEquals("Salonda", PairProtocol.cleanName("Salon\nda"))
        assertEquals(PairProtocol.UNNAMED, PairProtocol.cleanName(""))
        assertEquals(PairProtocol.UNNAMED, PairProtocol.cleanName(" ​\t "))
        assertEquals("a".repeat(40), PairProtocol.cleanName("a".repeat(60)))
        // Kesilen yerde boşluk kalmaz, iki parçalı karakterler bölünmez.
        assertEquals("a".repeat(39), PairProtocol.cleanName("a".repeat(39) + " b"))
        val emoji = "📱"
        assertEquals(emoji.repeat(40), PairProtocol.cleanName(emoji.repeat(45)))
    }
}
