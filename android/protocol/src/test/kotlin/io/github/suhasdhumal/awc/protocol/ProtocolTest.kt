package io.github.suhasdhumal.awc.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.Assert.assertThrows

class ProtocolTest {
    @Test
    fun kvMessageRoundTrips() {
        val m = KvMessage().set("a", "héllo").set("n", 42).set("b", byteArrayOf(0, 1, 2)).set("t", true)
        val p = KvMessage.parse(m.toBytes())
        assertEquals("héllo", p.str("a"))
        assertEquals(42, p.int("n"))
        assertArrayEquals(byteArrayOf(0, 1, 2), p.bytes("b"))
        assertTrue(p.bool("t"))
    }

    @Test
    fun kvMessageRejectsTruncatedData() {
        val bytes = KvMessage().set("a", "b").toBytes()
        assertThrows(java.io.IOException::class.java) { KvMessage.parse(bytes.copyOf(bytes.size - 1)) }
    }

    @Test
    fun samePairingCodeGivesSameKey() {
        val (tabletKey, hostKey) = pair("123456", "123 456")
        assertArrayEquals(tabletKey, hostKey)
    }

    @Test
    fun differentPairingCodeGivesDifferentKey() {
        val (tabletKey, hostKey) = pair("123456", "654321")
        assertFalse(tabletKey.contentEquals(hostKey))
    }

    private fun pair(tabletCode: String, hostCode: String): Pair<ByteArray, ByteArray> {
        val nonce = ByteArray(32) { it.toByte() }
        val tablet = PairingParty(isHost = false, code = tabletCode)
        val host = PairingParty(isHost = true, code = hostCode)
        val t1 = tablet.round1()
        val h1 = host.round1()
        host.receiveRound1(KvMessage.parse(t1.toBytes()))
        tablet.receiveRound1(KvMessage.parse(h1.toBytes()))
        val t2 = tablet.round2()
        val h2 = host.round2()
        host.receiveRound2(KvMessage.parse(t2.toBytes()))
        tablet.receiveRound2(KvMessage.parse(h2.toBytes()))
        return tablet.deriveKey(nonce) to host.deriveKey(nonce)
    }
}
