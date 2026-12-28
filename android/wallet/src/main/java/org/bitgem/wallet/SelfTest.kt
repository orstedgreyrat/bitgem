// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import android.util.Log

/**
 * Debug builds only: prints what the Kotlin port computes for fixed inputs, to compare line by line with the C# wallet
 * (scripts/test-android-wallet.sh). Started with: am start -n org.bitgem.wallet/.MainActivity --ez selftest true
 */
object SelfTest {
    private fun picture(m: Array<BooleanArray>, turn: Double): ByteArray {
        val noise = java.util.Random(1); val c = Math.cos(turn); val s = Math.sin(turn); val u = 6.3
        return ByteArray(640 * 480) { i ->
            val x = i % 640 - 320.0; val y = i / 640 - 240.0
            val col = Math.floor((x * c + y * s) / u + m.size / 2.0).toInt(); val row = Math.floor((y * c - x * s) / u + m.size / 2.0).toInt()
            val dark = row in m.indices && col in m.indices && m[row][col]
            ((if (dark) 70 else 170) + noise.nextInt(31) - 15).toByte()
        }
    }

    fun run() {
        fun say(s: String) = Log.i("BitgemSelfTest", s)
        val e = RecoveryWords.toEntropy("abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about")
        KeyTree(e).use { k ->
            say("seed00 " + k.seed(0, 0).hex())
            val a = Bech32m.encode("tgem", k.keyHash(0, 0))
            say("addr00 $a")
            say("addr01 " + Bech32m.encode("tgem", k.keyHash(0, 1)))
            say("addr10 " + Bech32m.encode("tgem", k.keyHash(1, 0)))
            val h = Bech32m.decode(a, Network.Test)
            val t = Transaction(listOf(TxInput("11".padStart(64, 'a'), 3, 5_000_000_000, h)), listOf(TxOutput(1_234_567_890, h), TxOutput(3_765_000_000, h)))
            say("sighash " + t.signatureHash(0).hex())
            say("vsize " + Transaction.virtualSize(2, 2))
            say("fin " + Finality.blocks(1000 * Amount.COIN, 7253000000, 2) + " " + Finality.blocks(10 * Amount.COIN, 7253000000, 100) + " " + Finality.time(Finality.most(5)))
            val m = QrCode.encode(a)
            say("qr " + sha256(m.joinToString("") { r -> r.joinToString("") { if (it) "1" else "0" } }.toByteArray()).hex())
            say("amount " + Amount.format(123456789012) + " " + Amount.short(99999999))
            // A signature made here must check out with the public key, as the node will check it.
            val seed = k.seed(0, 0); val pub = Mldsa.publicKey(seed)!!; val sig = Mldsa.sign(seed, t.signatureHash(0))!!
            say("signs " + Mldsa.verify(sig, t.signatureHash(0), pub) + " " + sig.size)
            seed.wipe()
            say("validator " + k.validatorSeed(0, 0).hex() + " " + k.validatorSeed(1, 3).hex())
            val box = Bech32m.encodeVault("gem", k.vaultHash())
            say("vault $box " + Bech32m.read(Bech32m.encodeVault("gemrt", k.vaultHash()), Network.Local, Network.Local.vaultHeight).contentEquals(k.vaultHash()))
            say("vault early " + runCatching { Bech32m.read(box, Network.Main, 5000) }.exceptionOrNull()?.message)
            val v = Transaction(listOf(TxInput("11".padStart(64, 'a'), 3, 5_000_000_000, k.vaultHash(), true)), listOf(TxOutput(1_234_567_890, h), TxOutput(3_765_000_000, k.vaultHash(), vault = true)))
            say("vault sighash " + v.signatureHash(0).hex())
            val began = System.nanoTime()
            say("vault signed " + v.sign { k.vaultSeed() }.size + " " + Transaction.virtualSize(1, 2, true))
            say("vault ms " + (System.nanoTime() - began) / 1_000_000)
            say("bond " + BondOrder.lockScript(h).hex())
            // The Miner's code as a camera would see it: turned, small, grey and with noise.
            val code = "bitgem:m/192.168.100.200,192.168.100.201:65535/abcdefghijklmnopqrstu_"
            for (turn in listOf(0, 90, 12, -25)) say("scan $turn " + (QrReader.read(picture(QrCode.encode(code), Math.toRadians(turn.toDouble())), 640, 480) == code))
        }
        say("done")
    }
}
