// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import java.nio.ByteBuffer
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

/** ML-DSA-44 from libbitgem_keys.so: the same C code as the node and bitgem-keys.dll on the PC. */
object Mldsa {
    const val SEED_SIZE = 32
    const val PUBLIC_KEY_SIZE = 1312
    const val SIGNATURE_SIZE = 2420

    init { System.loadLibrary("bitgem_keys") }

    @JvmStatic external fun publicKey(seed: ByteArray): ByteArray?
    /** Signs a 32-byte hash; the library checks the signature before giving it back. */
    @JvmStatic external fun sign(seed: ByteArray, hash: ByteArray): ByteArray?
    @JvmStatic external fun verify(signature: ByteArray, hash: ByteArray, publicKey: ByteArray): Boolean
}

/** SLH-DSA-SHA2-128s from the same library: the second signature of a vault. */
object Slhdsa {
    const val SEED_SIZE = 48
    const val PUBLIC_KEY_SIZE = 32
    const val SIGNATURE_SIZE = 7856

    init { System.loadLibrary("bitgem_keys") }

    @JvmStatic external fun publicKey(seed: ByteArray): ByteArray?
    /** Signs a 32-byte hash, in about a second; the library checks the signature before giving it back. */
    @JvmStatic external fun sign(seed: ByteArray, hash: ByteArray): ByteArray?
}

/** An error with a message that can be shown to the user. */
class WalletException(message: String) : Exception(message)

fun sha256(vararg parts: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").run { parts.forEach { update(it) }; digest() }
fun ByteArray.hex(): String = joinToString("") { "%02x".format(it) }
fun String.unhex(): ByteArray = ByteArray(length / 2) { substring(it * 2, it * 2 + 2).toInt(16).toByte() }
fun ByteArray.wipe() = fill(0)

/** The recovery words: BIP 39, English. 24 words hold 256 bits, 12 words hold 128 bits. As Core/Keys.cs. */
object RecoveryWords {
    lateinit var list: List<String>

    fun fromEntropy(entropy: ByteArray): List<String> {
        require(entropy.size == 16 || entropy.size == 32) { "128 or 256 bits expected" }
        val bits = entropy + sha256(entropy)[0]
        val words = (0 until entropy.size * 3 / 4).map { i ->
            var v = 0
            for (b in i * 11 until i * 11 + 11) v = v shl 1 or ((bits[b / 8].toInt() shr (7 - b % 8)) and 1)
            list[v]
        }
        bits.wipe()
        return words
    }

    /** Words typed by a person. Throws [WalletException] that says what is wrong. */
    fun toEntropy(text: String): ByteArray {
        val words = text.lowercase().split(Regex("\\s+")).filter { it.isNotEmpty() }
        if (words.size != 12 && words.size != 24) throw WalletException("Enter all 12 or 24 words. There are ${words.size} now.")
        val bits = ByteArray(words.size * 4 / 3 + 1)
        words.forEachIndexed { i, w ->
            val v = list.binarySearch(w)
            if (v < 0) throw WalletException("Word ${i + 1}, \"$w\", is not in the word list. Check the spelling.")
            for (k in 0 until 11) if ((v shr (10 - k)) and 1 != 0) bits[(i * 11 + k) / 8] = (bits[(i * 11 + k) / 8].toInt() or (128 shr ((i * 11 + k) % 8))).toByte()
        }
        val entropy = bits.copyOf(bits.size - 1)
        val check = sha256(entropy)[0].toInt() and (if (words.size == 12) 0xf0 else 0xff)
        if (check != (bits.last().toInt() and 0xff)) throw WalletException("These words do not belong together. Check each word and the order.")
        return entropy
    }
}

/**
 * All keys of one wallet, from its recovery words, exactly as on the PC (Core/Keys.cs KeyTree):
 *   master = PBKDF2-HMAC-SHA512(words, "mnemonic", 2048 rounds), as in BIP 39
 *   seed   = first 32 bytes of HMAC-SHA512(master, "Bitgem/ML-DSA-44/v1" || account || chain || index)
 * Chain 0 receives payments, chain 1 takes change.
 */
class KeyTree(entropy: ByteArray) : AutoCloseable {
    private val master: ByteArray

    init {
        val phrase = RecoveryWords.fromEntropy(entropy).joinToString(" ").toCharArray()
        val spec = PBEKeySpec(phrase, "mnemonic".toByteArray(), 2048, 512)
        master = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA512").generateSecret(spec).encoded
        spec.clearPassword(); phrase.fill(' ')
    }

    fun seed(chain: Int, index: Int, account: Int = 0): ByteArray {
        val mac = Mac.getInstance("HmacSHA512")
        mac.init(SecretKeySpec(master, "HmacSHA512"))
        mac.update(TAG)
        mac.update(ByteBuffer.allocate(12).putInt(account).putInt(chain).putInt(index).array())
        val full = mac.doFinal()
        val seed = full.copyOf(32)
        full.wipe()
        return seed
    }

    /** A key of the wallet's validator, as Core/Keys.cs ValidatorSeed. It opens none of the wallet's addresses, so the Miner may have it. */
    fun validatorSeed(role: Int, number: Int): ByteArray {
        val mac = Mac.getInstance("HmacSHA512")
        mac.init(SecretKeySpec(master, "HmacSHA512"))
        mac.update("Bitgem/validator/v1".toByteArray())
        mac.update(ByteBuffer.allocate(8).putInt(role).putInt(number).array())
        val full = mac.doFinal()
        val seed = full.copyOf(32)
        full.wipe()
        return seed
    }

    private fun part(tag: String, size: Int): ByteArray {
        val mac = Mac.getInstance("HmacSHA512")
        mac.init(SecretKeySpec(master, "HmacSHA512"))
        mac.update(tag.toByteArray())
        mac.update(ByteArray(12)) // account 0, chain 0, index 0
        val full = mac.doFinal()
        val seed = full.copyOf(size)
        full.wipe()
        return seed
    }

    /** The secret of the wallet's vault: the ML-DSA-44 seed and the SLH-DSA seed, one after the other. */
    fun vaultSeed(): ByteArray {
        val one = part("Bitgem/vault/ML-DSA-44/v1", Mldsa.SEED_SIZE); val two = part("Bitgem/vault/SLH-DSA-SHA2-128s/v1", Slhdsa.SEED_SIZE)
        return (one + two).also { one.wipe(); two.wipe() }
    }

    /** The hash of the vault's address: SHA-256 of both public keys. */
    fun vaultHash(): ByteArray {
        val seed = vaultSeed(); val one = seed.copyOf(Mldsa.SEED_SIZE); val two = seed.copyOfRange(Mldsa.SEED_SIZE, seed.size)
        try {
            return sha256(Mldsa.publicKey(one) ?: throw IllegalStateException("Key generation failed"), Slhdsa.publicKey(two) ?: throw IllegalStateException("Key generation failed"))
        } finally { seed.wipe(); one.wipe(); two.wipe() }
    }

    /** The key hash of an address: SHA-256 of the ML-DSA public key. */
    fun keyHash(chain: Int, index: Int): ByteArray {
        val seed = seed(chain, index)
        try { return sha256(Mldsa.publicKey(seed) ?: throw IllegalStateException("Key generation failed")) } finally { seed.wipe() }
    }

    override fun close() = master.wipe()

    companion object { private val TAG = "Bitgem/ML-DSA-44/v1".toByteArray() }
}

data class Network(val chain: String, val hrp: String) {
    /** What the person reads under the name of the app. */
    val label get() = when (chain) { "main" -> "Bitgem network"; "test" -> "Test network"; else -> "Practice network" }
    /** The explorer with --wallet-api that a new phone asks. */
    val server get() = if (chain == "main") "https://main.bitgem.org" else "http://testnet.bitgem.org:34480"
    /** The first block with vault addresses (gem2z...), as nVaultHeight in src/kernel/chainparams.cpp. Before it anyone could take coins sent to one. */
    val vaultHeight get() = when (chain) { "main" -> 1500; "test" -> 400; else -> practiceVaultHeight }
    companion object {
        /** Whether the main network has its first block: see Network.Launched in wallet-app/Core/Address.cs. */
        const val LAUNCHED = true
        val Default get() = if (LAUNCHED) Main else Test
        val Main = Network("main", "gem")
        val Test = Network("test", "tgem")
        /** The practice network of one computer, only for tests of debug builds. */
        var practiceVaultHeight = 0
        val Local = Network("regtest", "gemrt")
    }
}

/** Bitgem addresses: Bech32m, witness version 2, a 32-byte key hash. As Core/Address.cs. */
object Bech32m {
    private const val CHARS = "qpzry9x8gf2tvdw0s3jn54khce6mua7l"
    private const val CONST = 0x2bc830a3

    private fun polymod(values: List<Int>): Int {
        val gen = intArrayOf(0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3)
        var c = 1
        for (v in values) {
            val top = c ushr 25
            c = (c and 0x1ffffff) shl 5 xor v
            for (i in 0 until 5) if ((top shr i) and 1 != 0) c = c xor gen[i]
        }
        return c
    }

    private fun expand(hrp: String) = hrp.map { it.code shr 5 } + 0 + hrp.map { it.code and 31 }

    fun encode(hrp: String, program: ByteArray, version: Int = 2): String {
        val data = mutableListOf(version)
        var acc = 0; var bits = 0
        for (b in program) {
            acc = (acc shl 8 or (b.toInt() and 0xff)) and 0xfff
            bits += 8
            while (bits >= 5) { data.add((acc shr (bits - 5)) and 31); bits -= 5 }
        }
        if (bits > 0) data.add((acc shl (5 - bits)) and 31)
        val mod = polymod(expand(hrp) + data + List(6) { 0 }) xor (if (version == 0) 1 else CONST)
        for (i in 0 until 6) data.add((mod shr (5 * (5 - i))) and 31)
        return hrp + "1" + data.joinToString("") { CHARS[it].toString() }
    }

    /** A vault: witness version 5, written as bech32m with the prefix gem2 and the symbol z, without the 1 that follows a prefix (src/key_io.cpp). */
    fun encodeVault(hrp: String, hash: ByteArray): String = encode(hrp + "2", hash).let { hrp + "2" + it.substring(hrp.length + 2) }
    fun isVault(address: String, net: Network) = address.trim().lowercase().startsWith(net.hrp + "2")

    /** The hash of an address of either kind. [height] is that of the chain: a vault can only be paid from its first block on. */
    fun read(address: String, net: Network, height: Int): ByteArray {
        if (!isVault(address, net)) return decode(address, net)
        val a = address.trim()
        if (a != a.lowercase() && a != a.uppercase()) throw WalletException("The address mixes capital and small letters.")
        val hash = decode(net.hrp + "21" + a.lowercase().substring(net.hrp.length + 1), net.copy(hrp = net.hrp + "2"))
        if (height < net.vaultHeight) throw WalletException(if (net.vaultHeight == Int.MAX_VALUE) "Vault addresses do not work on this network yet." else "Vault addresses work from block %,d on.".format(java.util.Locale.US, net.vaultHeight))
        return hash
    }

    /** The 32-byte key hash of an address. Throws [WalletException] that says what is wrong. */
    fun decode(address: String, net: Network): ByteArray {
        var a = address.trim()
        if (a.isEmpty()) throw WalletException("Enter an address.")
        if (a != a.lowercase() && a != a.uppercase()) throw WalletException("The address mixes capital and small letters.")
        a = a.lowercase()
        val sep = a.lastIndexOf('1')
        if (sep < 1 || sep + 7 > a.length) throw WalletException("This is not a Bitgem address. It starts with ${net.hrp}1z.")
        val hrp = a.substring(0, sep)
        if (hrp != net.hrp) throw WalletException(
            if (hrp == "gem" || hrp == "tgem" || hrp == "gemrt") "This address belongs to another Bitgem network. Here an address starts with ${net.hrp}1z."
            else "This is not a Bitgem address. It starts with ${net.hrp}1z.")
        val data = a.substring(sep + 1).map { CHARS.indexOf(it) }
        if (a.length > 90 || data.size < 8 || data.contains(-1) || polymod(expand(hrp) + data) != (if (data[0] == 0) 1 else CONST))
            throw WalletException("There is a typing mistake in the address.")
        val out = mutableListOf<Byte>()
        var acc = 0; var bits = 0
        for (v in data.subList(1, data.size - 6)) {
            acc = (acc shl 5 or v) and 0xfff
            bits += 5
            if (bits >= 8) { bits -= 8; out.add((acc shr bits).toByte()) }
        }
        if (bits >= 5 || (acc and ((1 shl bits) - 1)) != 0 || data[0] != 2 || out.size != 32) throw WalletException("This kind of address is not supported.")
        return out.toByteArray()
    }
}

/** Amounts in ors: 1 GEM = 100,000,000 ors. As Core/Address.cs Amount. */
object Amount {
    const val COIN = 100_000_000L
    const val MAX = 44_000_000L * COIN

    fun format(v: Long): String = "%,.8f".format(java.util.Locale.US, java.math.BigDecimal(v).movePointLeft(8))
    /** Two decimals, cut and not rounded, so that a balance never shows more than there is. */
    fun short(v: Long): String = "%,.2f".format(java.util.Locale.US, java.math.BigDecimal(v).movePointLeft(8).setScale(2, java.math.RoundingMode.DOWN))

    fun parse(text: String): Long {
        val t = text.trim()
        if (t.contains(',')) throw WalletException("Use a point for decimals and no commas, for example 1250.5")
        val d = t.toBigDecimalOrNull()?.takeIf { it.signum() > 0 && !t.startsWith("+") } ?: throw WalletException("Enter an amount, for example 10 or 0.25")
        if (d > java.math.BigDecimal(44_000_000)) throw WalletException("That is more than all GEM that will ever exist.")
        if (d.scale() > 8 && d.stripTrailingZeros().scale() > 8) throw WalletException("GEM has at most 8 decimals.")
        return d.movePointRight(8).toLong()
    }
}
