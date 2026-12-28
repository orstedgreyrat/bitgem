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
 * The wallets on this phone, in the order they were added, and which one is open. Each has a file of its own (see [Vault]).
 * The first versions of the app had one wallet, in the file "wallet": it stays there and is the first of the list.
 */
class Wallets(private val context: Context) {
    private val p = context.getSharedPreferences("wallets", Context.MODE_PRIVATE)

    val all: List<Vault>
        get() = (p.getString("ids", null) ?: Vault.FIRST).split(',').filter { it.isNotEmpty() }.map { Vault(context, it) }.filter { it.exists }
    val open: Vault? get() = all.let { list -> list.firstOrNull { it.id == p.getString("open", null) } ?: list.firstOrNull() }

    fun choose(v: Vault) { p.edit().putString("open", v.id).apply() }

    /** Adds a wallet and opens it. Words that are here already open the wallet that has them. */
    fun add(entropy: ByteArray): Vault {
        val list = all
        val same = list.firstOrNull { v -> val e = v.entropy(); try { e.contentEquals(entropy) } finally { e.wipe() } }
        if (same != null) { choose(same); return same }
        val names = list.map { it.name.lowercase() }
        val name = if (list.isEmpty()) "Main wallet" else generateSequence(list.size + 1) { it + 1 }.map { "Wallet $it" }.first { it.lowercase() !in names }
        val v = Vault(context, java.util.UUID.randomUUID().toString().take(8))
        v.save(entropy, name)
        // Written at once: words that are saved but not in the list would be lost.
        if (!p.edit().putString("ids", (list.map { it.id } + v.id).joinToString(",")).putString("open", v.id).commit()) throw WalletException("The phone could not save the wallet. Is its storage full?")
        return v
    }

    /** Removes a wallet from this phone. Only its recovery words can bring it back. */
    fun forget(v: Vault) {
        val left = all.filter { it.id != v.id }
        p.edit().putString("ids", left.joinToString(",") { it.id }).remove("open").commit()
        v.forget()
        if (left.isEmpty()) p.edit().clear().apply()
    }
}

/**
 * One wallet on this phone. The recovery words (as their entropy) are encrypted with a key that Android keeps in its
 * keystore, in the phone's secure hardware where it has some, and that never leaves it. App backups are off, so the
 * words only leave the phone when the person writes them down.
 */
class Vault(context: Context, val id: String) {
    private val p = context.getSharedPreferences(if (id == FIRST) "wallet" else "wallet-$id", Context.MODE_PRIVATE)
    /** What all wallets of the app share. The first versions kept it in the file of their one wallet. */
    private val app = context.getSharedPreferences("wallets", Context.MODE_PRIVATE)
    private val old = context.getSharedPreferences("wallet", Context.MODE_PRIVATE)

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
        get() = (app.getString("server", null) ?: old.getString("server", null))?.takeUnless { it == Network.Test.server } ?: NET.server
        set(v) = app.edit().putString("server", v).apply()
    /** See [Finality]: 1 to 100 times the value. */
    var finalTimes: Int
        get() = app.getInt("finalTimes", old.getInt("finalTimes", Finality.DEFAULT))
        set(v) = app.edit().putInt("finalTimes", Finality.clamp(v)).apply()
    /** Whether a Bitgem Miner may ask this wallet for a validator: null when none was connected yet, false after Revoke. */
    var miner: Boolean?
        get() = if (p.contains("miner")) p.getBoolean("miner", false) else null
        set(v) = (if (v == null) p.edit().remove("miner") else p.edit().putBoolean("miner", v)).apply()
    /** The bond of a validator that was sent last, its GEM and when, until the server lists that validator: "id gem milliseconds". */
    var bond: String?
        get() = p.getString("bond", null)
        set(v) { p.edit().putString("bond", v).commit() }
    /** The address of this wallet's vault (gem2z...), which takes a moment to make. Empty: not made yet. The keys come from the recovery words. */
    var box: String
        get() = p.getString("box:${NET.chain}", "")!!
        set(v) = p.edit().putString("box:${NET.chain}", v).apply()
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
        if (!p.edit().clear().putString("words", Base64.encodeToString(box, Base64.NO_WRAP)).putString("name", name).commit()) throw WalletException("The phone could not save the wallet. Is its storage full?")
    }

    fun entropy(): ByteArray {
        val box = Base64.decode(p.getString("words", null) ?: throw IllegalStateException("No wallet"), Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, box, 0, 12))
        return c.doFinal(box, 12, box.size - 12)
    }

    fun forget() { p.edit().clear().commit() }

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        g.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build())
        return g.generateKey()
    }

    companion object {
        const val FIRST = "main"
        private const val ALIAS = "bitgem-wallet"
        var NET = Network.Default
    }
}
