// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

/**
 * QR codes of version 6 in bytes, line for line as Core/QrCode.cs, so the phone needs no library.
 * The scanned text is exactly the address as copied. Level H up to 58 characters, else Q up to 74.
 */
object QrCode {
    const val SIZE = 41
    private const val MAX_BYTES = 74
    private const val HIGH_BYTES = 58
    private const val BLOCKS = 4

    /** True is a dark module, [y][x]. */
    fun encode(text: String): Array<BooleanArray> {
        require(text.length <= MAX_BYTES && text.all { it in ' '..'~' }) { "Cannot be a QR code of this kind" }
        val high = text.length <= HIGH_BYTES
        val dataPerBlock = if (high) 15 else 19
        val ecPerBlock = if (high) 28 else 24
        val level = if (high) 2 else 3
        val words = interleave(dataWords(text, dataPerBlock), dataPerBlock, ecPerBlock)
        var best: Array<BooleanArray>? = null
        var bestPenalty = Int.MAX_VALUE
        for (mask in 0 until 8) {
            val m = draw(words, mask, level)
            val p = penalty(m)
            if (p < bestPenalty) { best = m; bestPenalty = p }
        }
        return best!!
    }

    private fun dataWords(text: String, dataPerBlock: Int): ByteArray {
        val bits = ArrayList<Boolean>()
        fun put(v: Int, n: Int) { for (i in n - 1 downTo 0) bits.add((v shr i) and 1 != 0) }
        put(4, 4)
        put(text.length, 8)
        for (c in text) put(c.code, 8)
        val total = BLOCKS * dataPerBlock * 8
        put(0, minOf(4, total - bits.size))
        while (bits.size % 8 != 0) bits.add(false)
        var pad = 0xec
        while (bits.size < total) { put(pad, 8); pad = pad xor 0xec xor 0x11 }
        return ByteArray(bits.size / 8) { b -> (0 until 8).fold(0) { a, k -> a shl 1 or (if (bits[b * 8 + k]) 1 else 0) }.toByte() }
    }

    private fun interleave(data: ByteArray, dataPerBlock: Int, ecPerBlock: Int): ByteArray {
        val blocks = (0 until BLOCKS).map { data.copyOfRange(it * dataPerBlock, (it + 1) * dataPerBlock) }
        val ec = blocks.map { reedSolomon(it, ecPerBlock) }
        val r = ArrayList<Byte>()
        for (i in 0 until dataPerBlock) for (b in blocks) r.add(b[i])
        for (i in 0 until ecPerBlock) for (b in ec) r.add(b[i].toByte())
        return r.toByteArray()
    }

    private fun mul(a: Int, b: Int): Int {
        var r = 0
        for (i in 7 downTo 0) { r = (r shl 1) xor ((r shr 7) * 0x11d); r = r xor (((b shr i) and 1) * a) }
        return r and 0xff
    }

    private fun reedSolomon(data: ByteArray, ec: Int): IntArray {
        val gen = IntArray(ec); gen[ec - 1] = 1
        var root = 1
        for (i in 0 until ec) {
            for (j in 0 until ec) { gen[j] = mul(gen[j], root); if (j + 1 < ec) gen[j] = gen[j] xor gen[j + 1] }
            root = mul(root, 2)
        }
        val rem = IntArray(ec)
        for (d in data) {
            val f = (d.toInt() and 0xff) xor rem[0]
            System.arraycopy(rem, 1, rem, 0, ec - 1)
            rem[ec - 1] = 0
            for (i in 0 until ec) rem[i] = rem[i] xor mul(gen[i], f)
        }
        return rem
    }

    private fun draw(words: ByteArray, mask: Int, level: Int): Array<BooleanArray> {
        val m = Array(SIZE) { BooleanArray(SIZE) }
        val used = Array(SIZE) { BooleanArray(SIZE) }
        fun set(x: Int, y: Int, dark: Boolean) { if (x in 0 until SIZE && y in 0 until SIZE) { m[y][x] = dark; used[y][x] = true } }
        for (i in 0 until SIZE) { set(6, i, i % 2 == 0); set(i, 6, i % 2 == 0) }
        for ((cx, cy) in listOf(3 to 3, SIZE - 4 to 3, 3 to SIZE - 4))
            for (dy in -4..4) for (dx in -4..4) { val d = maxOf(Math.abs(dx), Math.abs(dy)); set(cx + dx, cy + dy, d != 2 && d != 4) }
        for (dy in -2..2) for (dx in -2..2) set(34 + dx, 34 + dy, maxOf(Math.abs(dx), Math.abs(dy)) != 1)
        // Format: level (H = binary 10, Q = 11) and the mask, with its BCH code.
        val f = level shl 3 or mask
        var rem = f
        for (i in 0 until 10) rem = (rem shl 1) xor ((rem shr 9) * 0x537)
        val bits = ((f shl 10) or rem) xor 0x5412
        fun b(i: Int) = (bits shr i) and 1 != 0
        for (i in 0..5) set(8, i, b(i))
        set(8, 7, b(6)); set(8, 8, b(7)); set(7, 8, b(8))
        for (i in 9 until 15) set(14 - i, 8, b(i))
        for (i in 0 until 8) set(SIZE - 1 - i, 8, b(i))
        for (i in 8 until 15) set(8, SIZE - 15 + i, b(i))
        set(8, SIZE - 8, true)
        var n = 0
        var right = SIZE - 1
        while (right >= 1) {
            if (right == 6) right = 5
            for (v in 0 until SIZE) for (j in 0 until 2) {
                val x = right - j
                val y = if ((right + 1) and 2 == 0) SIZE - 1 - v else v
                if (used[y][x]) continue
                val dark = n < words.size * 8 && ((words[n shr 3].toInt() shr (7 - (n and 7))) and 1) != 0
                n++
                val flip = when (mask) {
                    0 -> (x + y) % 2 == 0; 1 -> y % 2 == 0; 2 -> x % 3 == 0; 3 -> (x + y) % 3 == 0
                    4 -> (x / 3 + y / 2) % 2 == 0; 5 -> x * y % 2 + x * y % 3 == 0; 6 -> (x * y % 2 + x * y % 3) % 2 == 0
                    else -> ((x + y) % 2 + x * y % 3) % 2 == 0
                }
                m[y][x] = dark xor flip
            }
            right -= 2
        }
        return m
    }

    private fun penalty(m: Array<BooleanArray>): Int {
        var p = 0; var dark = 0
        for (turn in 0 until 2) for (a in 0 until SIZE) {
            fun at(b: Int) = if (turn == 0) m[a][b] else m[b][a]
            var run = 0
            for (b in 0 until SIZE) {
                run = if (b > 0 && at(b) == at(b - 1)) run + 1 else 1
                if (run == 5) p += 3 else if (run > 5) p++
            }
            for (b in 0..SIZE - 11) {
                var v = 0
                for (k in 0 until 11) v = v shl 1 or (if (at(b + k)) 1 else 0)
                if (v == 0b10111010000 || v == 0b00001011101) p += 40
            }
        }
        for (y in 0 until SIZE) for (x in 0 until SIZE) {
            if (m[y][x]) dark++
            if (x > 0 && y > 0 && m[y][x] == m[y - 1][x] && m[y][x] == m[y][x - 1] && m[y][x] == m[y - 1][x - 1]) p += 3
        }
        return p + Math.abs(dark * 20 - SIZE * SIZE * 10) / (SIZE * SIZE) * 10
    }
}
