// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import android.app.ActivityManager
import android.content.Context

/** What the person chose, kept on the phone. */
class Prefs(context: Context) {
    private val p = context.getSharedPreferences("miner", Context.MODE_PRIVATE)
    val cores = Runtime.getRuntime().availableProcessors()
    /** Fast mode needs 2.3 GB; phones with less than 6 GB start with light mode. */
    private val bigMemory = ActivityManager.MemoryInfo().also { (context.getSystemService(Context.ACTIVITY_SERVICE) as ActivityManager).getMemoryInfo(it) }.totalMem >= 6L shl 30

    var address: String get() = p.getString("address", "")!!.takeIf { GemAddress.valid(it) } ?: ""; set(v) = p.edit().putString("address", v).apply()
    var chargingOnly: Boolean get() = p.getBoolean("charging", true); set(v) = p.edit().putBoolean("charging", v).apply()
    var screenOffOnly: Boolean get() = p.getBoolean("screenOff", false); set(v) = p.edit().putBoolean("screenOff", v).apply()
    var threads: Int get() = p.getInt("threads", maxOf(1, cores / 2)).coerceIn(1, cores); set(v) = p.edit().putInt("threads", v).apply()
    var pauseAbove: Int get() = p.getInt("pauseAbove", 42); set(v) = p.edit().putInt("pauseAbove", v).apply()
    var light: Boolean get() = p.getBoolean("light", !bigMemory); set(v) = p.edit().putBoolean("light", v).apply()
    /** A member to try first, chosen by the person; empty: any known member. */
    var helper: String get() = p.getString("helper", DEFAULT_HELPER)!!; set(v) = p.edit().putString("helper", v).apply()
    /** The pool of a validator that this phone joined, and whether it mines there; else it mines together, in the open pool. */
    var pool: Pool? get() = Pool.load(p.getString("pool", "")!!); set(v) = p.edit().putString("pool", v?.save() ?: "").apply()
    var inPool: Boolean get() = p.getBoolean("inPool", false); set(v) = p.edit().putBoolean("inPool", v).apply()
    var wanted: Boolean get() = p.getBoolean("wanted", false); set(v) = p.edit().putBoolean("wanted", v).apply()

    companion object {
        /** Whether the main network has its first block: see Network.Launched in wallet-app/Core/Address.cs. */
        const val LAUNCHED = true
        var NET = if (LAUNCHED) "gem" else "tgem"; private set
        /** Where a new phone starts looking for members: the meeting point of the network. More seeds, run by
         *  different people, belong in this list; any one of them is enough. */
        var SEEDS = listOf(if (LAUNCHED) "main.bitgem.org:24446" else "testnet.bitgem.org:34446"); private set
        /** The server of the network, which knows the names of the validators. */
        var SITE = if (LAUNCHED) "https://main.bitgem.org" else "http://testnet.bitgem.org:34480"; private set
        var PRACTICE = false; private set
        /** Debug builds only: the practice network of one computer, for tests. */
        fun practice(net: String, seed: String) { NET = net; SEEDS = listOf(seed); SITE = ""; PRACTICE = true }
        const val DEFAULT_HELPER = ""
        const val RESUME_BELOW = 5
    }
}

/** Checks a GEM address (bech32m, witness version 2, 32 bytes) of this network. */
object GemAddress {
    private const val CHARSET = "qpzry9x8gf2tvdw0s3jn54khce6mua7l"
    private fun polymod(v: IntArray): Int {
        val g = intArrayOf(0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3)
        var chk = 1
        for (x in v) { val b = chk ushr 25; chk = (chk and 0x1ffffff) shl 5 xor x; for (i in 0..4) if ((b shr i) and 1 == 1) chk = chk xor g[i] }
        return chk
    }
    fun valid(a: String, hrp: String = Prefs.NET): Boolean {
        val s = a.trim().lowercase()
        if (!s.startsWith(hrp + "1") || s.length != hrp.length + 1 + 1 + 52 + 6) return false
        val data = s.substring(hrp.length + 1).map { CHARSET.indexOf(it) }
        if (data.any { it < 0 } || data[0] != 2) return false
        val v = hrp.map { it.code shr 5 } + 0 + hrp.map { it.code and 31 } + data
        return polymod(v.toIntArray()) == 0x2bc830a3
    }
    /** A vault, as gem2z...: bech32m with the prefix gem2, written without the 1 that follows a prefix. A validator may have its pool's fee paid to one. */
    fun validVault(a: String, hrp: String = Prefs.NET): Boolean = a.startsWith(hrp + "2") && valid(hrp + "21" + a.substring(hrp.length + 1), hrp + "2")
}
