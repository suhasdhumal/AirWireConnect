package io.github.suhasdhumal.awc

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import io.github.suhasdhumal.awc.protocol.AwcClient
import io.github.suhasdhumal.awc.protocol.PairedHost
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Computers this tablet has paired with. The pairing secret is encrypted with a key that lives in the
 * Android Keystore and never leaves it; the rest (names, certificate fingerprints) is not secret.
 */
class PairedHosts(context: Context) {
    private val prefs = context.getSharedPreferences("awc_pairing", Context.MODE_PRIVATE)

    fun all(): List<PairedHost> = prefs.getStringSet(KEY_IDS, emptySet()).orEmpty().mapNotNull(::load)

    fun byFingerprint(fp: ByteArray): PairedHost? = load(AwcClient.hex(fp))

    fun byHostId(hostId: String): PairedHost? = all().firstOrNull { it.hostId == hostId }

    fun save(h: PairedHost) {
        val id = AwcClient.hex(h.fingerprint)
        val (iv, ct) = encrypt(h.token)
        prefs.edit()
            .putString("$id.hostId", h.hostId)
            .putString("$id.name", h.name)
            .putString("$id.pid", h.pairingId)
            .putString("$id.iv", Base64.encodeToString(iv, Base64.NO_WRAP))
            .putString("$id.token", Base64.encodeToString(ct, Base64.NO_WRAP))
            .putStringSet(KEY_IDS, prefs.getStringSet(KEY_IDS, emptySet()).orEmpty() + id)
            .apply()
    }

    fun forget(fp: ByteArray) {
        val id = AwcClient.hex(fp)
        prefs.edit().apply {
            listOf("hostId", "name", "pid", "iv", "token").forEach { remove("$id.$it") }
            putStringSet(KEY_IDS, prefs.getStringSet(KEY_IDS, emptySet()).orEmpty() - id)
        }.apply()
    }

    fun forgetAll() {
        prefs.edit().clear().apply()
    }

    private fun load(id: String): PairedHost? {
        val iv = prefs.getString("$id.iv", null) ?: return null
        val ct = prefs.getString("$id.token", null) ?: return null
        val token = try {
            decrypt(Base64.decode(iv, Base64.NO_WRAP), Base64.decode(ct, Base64.NO_WRAP))
        } catch (_: Exception) {
            return null       // key gone (for example after a restore): pair again
        }
        return PairedHost(
            hostId = prefs.getString("$id.hostId", "") ?: "",
            name = prefs.getString("$id.name", "Computer") ?: "Computer",
            fingerprint = hexToBytes(id),
            pairingId = prefs.getString("$id.pid", null) ?: return null,
            token = token,
        )
    }

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return gen.generateKey()
    }

    private fun encrypt(data: ByteArray): Pair<ByteArray, ByteArray> {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key())
        return c.iv to c.doFinal(data)
    }

    private fun decrypt(iv: ByteArray, ct: ByteArray): ByteArray {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
        return c.doFinal(ct)
    }

    private fun hexToBytes(s: String) = ByteArray(s.length / 2) { s.substring(it * 2, it * 2 + 2).toInt(16).toByte() }

    private companion object {
        const val KEY_IDS = "ids"
        const val KEY_ALIAS = "awc-pairing"
    }
}
