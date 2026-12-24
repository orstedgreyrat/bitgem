// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import java.io.ByteArrayOutputStream

class TxInput(val txId: String, val vout: Int, val value: Long, val keyHash: ByteArray)
/** Pays an address, or an output script of another kind when [raw] is given. */
class TxOutput(val value: Long, val keyHash: ByteArray, val raw: ByteArray? = null)

/** A payment from ML-DSA outputs to ML-DSA outputs, byte for byte as Core/Transaction.cs. */
class Transaction(private val inputs: List<TxInput>, private val outputs: List<TxOutput>) {

    fun signatureHash(input: Int): ByteArray {
        val w = Writer()
        w.bytes(TAG_HASH).bytes(TAG_HASH)
        w.byte(0).byte(0).u32(VERSION).u32(LOCK_TIME) // epoch, SIGHASH_DEFAULT
        w.bytes(hash { s -> inputs.forEach { outPoint(s, it) } })
        w.bytes(hash { s -> inputs.forEach { s.u64(it.value) } })
        w.bytes(hash { s -> inputs.forEach { script(s, it.keyHash) } })
        w.bytes(hash { s -> inputs.forEach { _ -> s.u32(SEQUENCE) } })
        w.bytes(hash { s -> outputs.forEach { output(s, it) } })
        w.byte(0).u32(input.toLong()) // key path, no annex
        return sha256(w.toByteArray())
    }

    /** The signed transaction. [seedOf] gives the key seed of an input; the seed is wiped after use. */
    fun sign(seedOf: (TxInput) -> ByteArray): ByteArray {
        val w = Writer()
        w.u32(VERSION).byte(0).byte(1).compact(inputs.size.toLong())
        for (i in inputs) { outPoint(w, i); w.byte(0).u32(SEQUENCE) }
        w.compact(outputs.size.toLong())
        for (o in outputs) output(w, o)
        inputs.forEachIndexed { n, input ->
            val seed = seedOf(input)
            try {
                val pub = Mldsa.publicKey(seed) ?: throw IllegalStateException("Key generation failed")
                if (!sha256(pub).contentEquals(input.keyHash)) throw IllegalStateException("Wrong key for an input")
                val sig = Mldsa.sign(seed, signatureHash(n)) ?: throw IllegalStateException("Signing failed")
                w.compact(2).compact(sig.size.toLong()).bytes(sig).compact(pub.size.toLong()).bytes(pub)
            } finally { seed.wipe() }
        }
        return w.u32(LOCK_TIME).toByteArray()
    }

    private fun outPoint(w: Writer, i: TxInput) { w.bytes(i.txId.unhex().reversedArray()).u32(i.vout.toLong()) }
    private fun output(w: Writer, o: TxOutput) { w.u64(o.value); if (o.raw == null) script(w, o.keyHash) else w.compact(o.raw.size.toLong()).bytes(o.raw) }
    private fun script(w: Writer, keyHash: ByteArray) { w.byte(34).byte(0x52).byte(32).bytes(keyHash) }
    private fun hash(write: (Writer) -> Unit): ByteArray { val w = Writer(); write(w); return sha256(w.toByteArray()) }

    class Writer {
        private val s = ByteArrayOutputStream()
        fun byte(b: Int) = apply { s.write(b) }
        fun bytes(b: ByteArray) = apply { s.write(b) }
        fun u16(v: Int) = apply { s.write(v and 0xff); s.write(v ushr 8 and 0xff) }
        fun u32(v: Long) = apply { for (i in 0 until 4) s.write((v ushr (8 * i) and 0xff).toInt()) }
        fun u64(v: Long) = apply { for (i in 0 until 8) s.write((v ushr (8 * i) and 0xff).toInt()) }
        fun compact(v: Long) = if (v < 253) byte(v.toInt()) else if (v <= 0xffff) byte(253).u16(v.toInt()) else throw IllegalArgumentException("Too many")
        fun toByteArray(): ByteArray = s.toByteArray()
    }

    companion object {
        // The signature message is the one of BIP 341 with its own tag, see src/script/interpreter.cpp.
        private val TAG_HASH = sha256("Bitgem/MLDSASighash".toByteArray())
        private const val VERSION = 2L
        private const val SEQUENCE = 0xfffffffdL
        private const val LOCK_TIME = 0L

        /** Size used for fees, rounded up: the witness counts at a quarter. */
        fun virtualSize(inputs: Int, outputs: Int): Long {
            val basis = 4 + 1 + 41L * inputs + 1 + 43L * outputs + 4
            val witness = 2 + (1 + 3 + Mldsa.SIGNATURE_SIZE + 3 + Mldsa.PUBLIC_KEY_SIZE).toLong() * inputs
            return (basis * 4 + witness + 3) / 4
        }
    }
}

/**
 * When a received GEM payment counts as final, as Core/Finality.cs: until rewriting it would cost [times] its value in
 * block rewards. The receiver chooses [times], 1 to 100.
 */
object Finality {
    const val FEWEST = 1
    const val HIGHEST = 100
    const val DEFAULT = 2

    fun clamp(times: Int) = times.coerceIn(FEWEST, HIGHEST)
    fun least(times: Int) = minOf(48, 6 * clamp(times))
    fun most(times: Int) = (96 * clamp(times)).coerceIn(288, 2016)

    fun blocks(amount: Long, reward: Long, times: Int = DEFAULT): Int {
        val t = clamp(times)
        if (reward <= 0) return least(t)
        return Math.ceil(t.toDouble() * Math.abs(amount) / reward).coerceIn(least(t).toDouble(), most(t).toDouble()).toInt()
    }

    fun time(blocks: Int): String {
        val minutes = blocks * 5
        if (minutes < 60) return "$minutes minutes"
        if (minutes < 24 * 60) { val h = minutes / 60.0; return if (h == 1.0) "1 hour" else "${trim(h)} hours" }
        val d = minutes / 1440.0
        return if (d == 1.0) "1 day" else "${trim(d)} days"
    }

    private fun trim(v: Double) = if (v == Math.floor(v)) v.toLong().toString() else "%.1f".format(java.util.Locale.US, v)
}
