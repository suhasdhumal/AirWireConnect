package io.github.suhasdhumal.awc.protocol

import org.bouncycastle.crypto.agreement.jpake.JPAKEParticipant
import org.bouncycastle.crypto.agreement.jpake.JPAKEPrimeOrderGroups
import org.bouncycastle.crypto.agreement.jpake.JPAKERound1Payload
import org.bouncycastle.crypto.agreement.jpake.JPAKERound2Payload
import org.bouncycastle.crypto.digests.SHA256Digest
import org.bouncycastle.util.BigIntegers
import java.io.IOException
import java.math.BigInteger
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * One-time pairing with the code shown on the computer, using J-PAKE (RFC 8236). The code is never sent,
 * and what crosses the network can't be used to guess it offline. Mirrors windows/Awc.Protocol/Pairing.cs.
 */
class PairingParty(isHost: Boolean, code: String) {
    private val partnerId = if (isHost) TABLET_ID else HOST_ID
    private val p = JPAKEParticipant(
        if (isHost) HOST_ID else TABLET_ID, normalizeCode(code).toCharArray(),
        JPAKEPrimeOrderGroups.NIST_3072, SHA256Digest(), SecureRandom(),
    )

    fun round1(): KvMessage {
        val r = p.createRound1PayloadToSend()
        return KvMessage().set("id", r.participantId)
            .set("gx1", u(r.gx1)).set("gx2", u(r.gx2))
            .set("zkp1a", u(r.knowledgeProofForX1[0])).set("zkp1b", u(r.knowledgeProofForX1[1]))
            .set("zkp2a", u(r.knowledgeProofForX2[0])).set("zkp2b", u(r.knowledgeProofForX2[1]))
    }

    fun receiveRound1(m: KvMessage) {
        val id = m.str("id")
        if (id != partnerId) throw IOException("Unexpected pairing partner")
        p.validateRound1PayloadReceived(
            JPAKERound1Payload(id, b(m, "gx1"), b(m, "gx2"),
                arrayOf(b(m, "zkp1a"), b(m, "zkp1b")), arrayOf(b(m, "zkp2a"), b(m, "zkp2b"))),
        )
    }

    fun round2(): KvMessage {
        val r = p.createRound2PayloadToSend()
        return KvMessage().set("id", r.participantId).set("a", u(r.a))
            .set("zkpa", u(r.knowledgeProofForX2s[0])).set("zkpb", u(r.knowledgeProofForX2s[1]))
    }

    fun receiveRound2(m: KvMessage) {
        val id = m.str("id")
        if (id != partnerId) throw IOException("Unexpected pairing partner")
        p.validateRound2PayloadReceived(JPAKERound2Payload(id, b(m, "a"), arrayOf(b(m, "zkpa"), b(m, "zkpb"))))
    }

    fun deriveKey(serverNonce: ByteArray): ByteArray {
        val km = BigIntegers.asUnsignedByteArray(p.calculateKeyingMaterial())
        return sha256("AWC2-PAIR-K".toByteArray(Charsets.US_ASCII), km, serverNonce)
    }

    companion object {
        const val TABLET_ID = "awc-tablet"
        const val HOST_ID = "awc-host"

        fun normalizeCode(code: String) = code.filter { it in '0'..'9' }

        fun confirmMac(key: ByteArray, fromHost: Boolean, hostFingerprint: ByteArray, serverNonce: ByteArray) =
            hmac(key, (if (fromHost) "AWC2-S" else "AWC2-C").toByteArray(Charsets.US_ASCII), hostFingerprint, serverNonce)

        fun token(key: ByteArray) = hmac(key, "AWC2-TOKEN".toByteArray(Charsets.US_ASCII))

        fun authProof(token: ByteArray, serverNonce: ByteArray, hostFingerprint: ByteArray) =
            hmac(token, "AWC2-AUTH".toByteArray(Charsets.US_ASCII), serverNonce, hostFingerprint)

        fun sha256(vararg parts: ByteArray): ByteArray {
            val d = MessageDigest.getInstance("SHA-256")
            parts.forEach(d::update)
            return d.digest()
        }

        fun hmac(key: ByteArray, vararg parts: ByteArray): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(key, "HmacSHA256"))
            parts.forEach(mac::update)
            return mac.doFinal()
        }

        private fun u(v: BigInteger) = BigIntegers.asUnsignedByteArray(v)
        private fun b(m: KvMessage, key: String) = BigInteger(1, m.bytes(key))
    }
}
