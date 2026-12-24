// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * The wallet on this phone. The recovery words (as their entropy) are encrypted with a key that Android keeps in its
 * keystore, in the phone's secure hardware where it has some, and that never leaves it. App backups are off, so the
 * words only leave the phone when the person writes them down.
 */
class Vault(context: Context) {
    private val p = context.getSharedPreferences("wallet", Context.MODE_PRIVATE)

    val exists get() = p.contains("words")
    var name: String
        get() = p.getString("name", "Main wallet")!!
        set(v) = p.edit().putString("name", v).apply()
    var nextReceive: Int
        get() = p.getInt("nextReceive", 0)
        set(v) = p.edit().putInt("nextReceive", v).apply()
    var nextChange: Int
        get() = p.getInt("nextChange", 0)
        set(v) = p.edit().putInt("nextChange", v).apply()
    var server: String
        get() = p.getString("server", DEFAULT_SERVER)!!
        set(v) = p.edit().putString("server", v).apply()
    /** See [Finality]: 1 to 100 times the value. */
    var finalTimes: Int
        get() = p.getInt("finalTimes", Finality.DEFAULT)
        set(v) = p.edit().putInt("finalTimes", Finality.clamp(v)).apply()
    /** Payments this phone sent that may not be in a block yet: their change can be spent at once. */
    var sent: Set<String>
        get() = p.getStringSet("sent", emptySet())!!
        set(v) = p.edit().putStringSet("sent", v).apply()
    fun note(tx: String): String = p.getString("note:$tx", "")!!
    fun setNote(tx: String, note: String) = p.edit().putString("note:$tx", note).apply()

    fun save(entropy: ByteArray, name: String) {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key())
        val box = c.iv + c.doFinal(entropy)
        p.edit().clear().putString("words", Base64.encodeToString(box, Base64.NO_WRAP)).putString("name", name).apply()
    }

    fun entropy(): ByteArray {
        val box = Base64.decode(p.getString("words", null) ?: throw IllegalStateException("No wallet"), Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, box, 0, 12))
        return c.doFinal(box, 12, box.size - 12)
    }

    /** Removes the wallet from this phone. Only its recovery words can bring it back. */
    fun forget() { p.edit().clear().apply() }

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        g.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build())
        return g.generateKey()
    }

    companion object {
        private const val ALIAS = "bitgem-wallet"
        /** The explorer with --wallet-api on the test network's meeting point. */
        const val DEFAULT_SERVER = "http://testnet.bitgem.org:34480"
        var NET = Network.Test
    }
}
