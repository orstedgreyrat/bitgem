// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import android.util.Base64
import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.security.GeneralSecurityException
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * This phone and Bitgem Miner on a PC in the same local network, the other half of Core/PhoneLink.cs. The QR code gives the
 * PC's address and a key for this one time; every message is sealed with it (AES-128-GCM).
 */
class MinerLink private constructor(private val socket: Socket, private val key: ByteArray) : AutoCloseable {
    private val input = DataInputStream(socket.getInputStream())
    private val output = DataOutputStream(socket.getOutputStream())
    private var count = 0

    /** Says something and waits for the answer. */
    fun ask(o: JSONObject): JSONObject {
        try {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"))
            c.updateAAD(tag('w', count))
            val sealed = c.doFinal(o.toString().toByteArray())
            output.writeInt(c.iv.size + sealed.size); output.write(c.iv); output.write(sealed); output.flush()
            val size = input.readInt()
            if (size !in 28..65536) throw IOException("Not a message of this kind")
            val box = ByteArray(size); input.readFully(box)
            val d = Cipher.getInstance("AES/GCM/NoPadding")
            d.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, box, 0, 12))
            d.updateAAD(tag('m', count))
            val answer = JSONObject(d.doFinal(box, 12, size - 12).toString(Charsets.UTF_8))
            count++
            if (answer.has("error")) throw WalletException(answer.getString("error"))
            return answer
        } catch (e: IOException) {
            throw WalletException("Bitgem Miner closed the connection. Open a new code there and scan again.")
        } catch (e: GeneralSecurityException) {
            throw WalletException("This is not the right code any more. Open a new one in Bitgem Miner.")
        }
    }

    override fun close() { key.wipe(); runCatching { socket.close() } }

    companion object {
        private val FORM = Regex("^bitgem:m/([0-9.,]{7,31}):(\\d{1,5})/([A-Za-z0-9_-]{22})$")
        private fun tag(from: Char, number: Int) = "bitgem-link-1|$from|$number".toByteArray()

        fun isCode(text: String) = FORM.matches(text)

        /** Only a computer in the own network: such a code never leads out to the internet. */
        private fun isLocal(host: String): Boolean {
            val b = host.split('.').map { it.toIntOrNull() ?: return false }
            return b.size == 4 && b.all { it in 0..255 } && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] in 16..31)
        }

        fun open(text: String): MinerLink {
            val m = FORM.matchEntire(text) ?: throw WalletException("This is not a code of Bitgem Miner.")
            val (hosts, port, key) = m.destructured
            for (h in hosts.split(',').filter(::isLocal)) {
                val s = Socket()
                try {
                    s.connect(InetSocketAddress(h, port.toInt()), 4000)
                    s.soTimeout = 60_000
                    return MinerLink(s, Base64.decode(key, Base64.URL_SAFE or Base64.NO_PADDING))
                } catch (e: Exception) { runCatching { s.close() } }
            }
            throw WalletException("Cannot reach the PC. Is this phone in the same Wi-Fi, and does the PC's firewall let Bitgem Miner in?")
        }
    }
}

/** The validator that the Miner asks for. */
class BondOrder(o: JSONObject) {
    val owner: String = o.getString("owner")
    val days: Int = o.getInt("days")
    val commission: Int = o.getInt("commission")
    val renew: Boolean = o.getBoolean("renew")
    val name: String = o.getString("name")
    /** Gets the reward every day. */
    val reward: String = o.optString("reward").ifEmpty { owner }
    /** Whole GEM to lock, in steps of 100. An older Miner does not say it. */
    val gem: Int = o.optInt("gem", 10_000).also { if (it < 10_000 || it > 44_000_000 || it % 100 != 0) throw WalletException("The amount to lock is not right.") }
    val bond get() = gem * Amount.COIN
    val gems get() = String.format(java.util.Locale.US, "%,d GEM", gem)
    val lock get() = when (days) { 180 -> "6 months"; 365 -> "1 year"; else -> "$days days" }

    companion object {
        /** For the small fees of signing, as ValidatorService.FeeMoney. */
        const val FEES = 10 * Amount.COIN

        /** Whether the record of a bond (Core/BondCheck.cs) names this owner, and this reward address with its kind. */
        fun names(script: ByteArray, owner: ByteArray, reward: ByteArray, vault: Boolean): Boolean {
            val all = java.io.ByteArrayOutputStream(); var at = 1
            fun next(): Int = if (at < script.size) script[at++].toInt() and 0xff else -1
            while (at < script.size) {
                var size = next()
                if (size == 0x4c) size = next() else if (size == 0x4d) { val low = next(); size = low or (next() shl 8) } else if (size > 75) return false
                if (size < 0 || size > script.size - at) return false
                all.write(script, at, size); at += size
            }
            val r = all.toByteArray()
            return r.size > 74 && r.copyOf(4).contentEquals("GEMS".toByteArray()) && r[4] == 7.toByte() && (r[8].toInt() and 0xc0) == (if (vault) 0x40 else 0) &&
                r.copyOfRange(10, 42).contentEquals(owner) && r.copyOfRange(42, 74).contentEquals(reward)
        }

        /** The output that only the owner can spend again (src/bitgem/finality/chain.cpp LockOutput, an open bond). */
        fun lockScript(owner: ByteArray): ByteArray {
            val script = byteArrayOf(0x00, 0xb1.toByte(), 0x75, 0x76, 0xa8.toByte(), 0x20) + owner + byteArrayOf(0x88.toByte(), 0xac.toByte())
            return byteArrayOf(0x53, 0x20) + sha256(script)
        }
    }
}
