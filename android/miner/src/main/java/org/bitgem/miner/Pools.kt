// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URL
import java.security.MessageDigest
import kotlin.concurrent.thread

/** Checks a signature of a validator, with the same code as the node. */
object Mldsa {
    init { System.loadLibrary("bitgem_verify") }
    @JvmStatic external fun verify(signature: ByteArray, hash: ByteArray, publicKey: ByteArray): Boolean
}

private fun sha256(b: ByteArray) = MessageDigest.getInstance("SHA-256").digest(b)
private fun ByteArray.hex() = joinToString("") { "%02x".format(it) }
private fun String.unhex() = ByteArray(length / 2) { substring(it * 2, it * 2 + 2).toInt(16).toByte() }

/** The pool of a validator, as the validator signed it. */
data class Pool(val validator: String, val fee: Int, val payTo: String, val name: String = "", val time: Long = 0, val open: Boolean = false, val members: Int = 0, val speed: Long = 0) {
    /** Names the share chain of this pool. Another fee is another pool. See wallet-app/Core/PoolBoard.cs. */
    val tag: String by lazy { sha256("bitgem-pool 1|$validator|$fee|$payTo".toByteArray()).hex().substring(0, 32) }
    val title get() = name.ifEmpty { "Validator ${validator.take(8)}" }

    fun save(): String = JSONObject().put("validator", validator).put("fee", fee).put("payTo", payTo).put("name", name).toString()

    companion object {
        const val MAX_FEE = 5
        fun load(s: String): Pool? = runCatching { JSONObject(s).let { Pool(it.getString("validator"), it.getInt("fee"), it.getString("payTo"), it.optString("name")) } }.getOrNull()
            ?.takeIf { it.validator.length == 64 && it.fee in 0..MAX_FEE && (GemAddress.valid(it.payTo) || GemAddress.validVault(it.payTo)) }

        /** An offer that the validator's own key signed for this network a short while ago, or null. */
        fun signed(o: JSONObject): Pool? = runCatching {
            val p = Pool(o.getString("Validator"), o.getInt("Fee"), o.getString("PayTo"), "", o.getLong("Time"), o.getBoolean("Open"), o.getInt("Members"), o.getLong("Speed"))
            val key = o.getString("Key").unhex()
            val hash = sha256("bitgem-pool-offer 1|${Prefs.NET}|${p.validator}|${p.fee}|${p.payTo}|${p.time}|${if (p.open) 1 else 0}|${p.members}|${p.speed}".toByteArray())
            p.takeIf { it.fee in 0..MAX_FEE && it.members >= 0 && it.speed >= 0 && Pools.fresh(it) && (GemAddress.valid(it.payTo) || GemAddress.validVault(it.payTo)) && sha256(key).reversedArray().hex() == it.validator && Mldsa.verify(o.getString("Signature").unhex(), hash, key) }
        }.getOrNull()
    }
}

/** The pools that validators have open now. Members of any pool pass on what they know about the others. */
object Pools {
    /** Null: nobody answered yet. */
    val open = MutableStateFlow<List<Pool>?>(null)
    /** Nobody answered the last time. */
    val silent = MutableStateFlow(false)
    private const val LASTS = 900L
    private val offers = HashMap<String, Pool>()
    private val hosts = HashMap<String, List<String>>()
    private var names: Map<String, String>? = null
    private var namesAt = 0L
    private var busy = false

    fun fresh(p: Pool) = kotlin.math.abs(System.currentTimeMillis() / 1000 - p.time) < LASTS
    /** The members of a pool that can be reached. */
    fun hostsOf(tag: String): List<String> = synchronized(this) { hosts[tag] ?: emptyList() }

    /** Asks a few members which pools are open. Takes seconds: not for the thread of the window. */
    fun refresh(also: List<String>) {
        val ask = synchronized(this) {
            if (busy) return
            busy = true
            (Prefs.SEEDS + (also + hosts.values.flatten()).shuffled()).filter { Members.valid(it) }.distinct().take(4)
        }
        try {
            var answers = 0
            val all = ask.map { a -> thread(isDaemon = true) { if (runCatching { ask(a) }.getOrDefault(false)) synchronized(this) { answers++ } } } + thread(isDaemon = true) { runCatching { askNames() } }
            val end = System.currentTimeMillis() + 15_000
            all.forEach { it.join(maxOf(1, end - System.currentTimeMillis())) }
            synchronized(this) {
                offers.values.removeAll { !fresh(it) }
                val known = names
                // The server of the network knows all validators and their names. Without it the list has no names.
                val list = offers.values.filter { it.open && (known == null || known.containsKey(it.validator)) }.map { it.copy(name = known?.get(it.validator) ?: "") }
                silent.value = answers == 0
                if (answers > 0 || list.isNotEmpty()) open.value = list.sortedWith(compareByDescending<Pool> { it.members }.thenBy { it.title })
            }
        } finally { synchronized(this) { busy = false } }
    }

    private fun ask(address: String): Boolean = Socket().use { s ->
        s.connect(InetSocketAddress(Members.host(address), Members.port(address)), 6_000)
        s.soTimeout = 8_000
        val have = JSONObject()
        synchronized(this) { offers.values.forEach { have.put(it.validator, it.time) } }
        s.getOutputStream().apply { write((JSONObject().put("t", "board").put("net", Prefs.NET).put("me", "").put("serves", "").put("port", 0).put("have", have).toString() + "\n").toByteArray()); flush() }
        val lines = Limited(s.getInputStream(), 4 shl 20).bufferedReader()
        while (true) {
            val m = JSONObject(lines.readLine() ?: return false)
            // Every member greets first.
            if (m.optString("t") != "board") continue
            val list = m.getJSONArray("offers")
            for (i in 0 until minOf(100, list.length())) {
                val p = Pool.signed(list.getJSONObject(i)) ?: continue
                synchronized(this) { if (offers[p.validator].let { it == null || it.time < p.time }) offers[p.validator] = p }
            }
            val h = m.optJSONObject("hosts")
            if (h != null) for (tag in h.keys().asSequence().take(200)) {
                val at = h.getJSONArray(tag)
                val some = (0 until minOf(16, at.length())).map { at.getString(it) }.filter { public(it) }
                synchronized(this) { if (some.isNotEmpty()) hosts[tag] = (some + (hosts[tag] ?: emptyList())).distinct().take(16) }
            }
            return true
        }
        @Suppress("UNREACHABLE_CODE") false
    }

    /** Somebody else names these: only numbers, and on the real networks only addresses of the internet. */
    private fun public(a: String): Boolean {
        if (!Members.valid(a)) return false
        val host = Members.host(a)
        if (!host.contains(':') && !host.matches(Regex("[0-9.]+"))) return false
        val ip = runCatching { InetAddress.getByName(host) }.getOrNull() ?: return false
        return Prefs.PRACTICE || !(ip.isLoopbackAddress || ip.isAnyLocalAddress || ip.isLinkLocalAddress || ip.isSiteLocalAddress || ip.isMulticastAddress)
    }

    private fun askNames() {
        if (Prefs.SITE.isEmpty() || names != null && System.currentTimeMillis() - namesAt < 600_000) return
        val c = URL(Prefs.SITE + "/api/validators").openConnection() as HttpURLConnection
        try {
            c.connectTimeout = 6_000; c.readTimeout = 8_000
            val list = JSONObject(Limited(c.inputStream, 4 shl 20).bufferedReader().readText()).getJSONArray("validators")
            val found = (0 until list.length()).associate { i -> list.getJSONObject(i).let { it.getString("id") to it.optString("name") } }
            synchronized(this) { names = found; namesAt = System.currentTimeMillis() }
        } finally { c.disconnect() }
    }

    /** Ends after [left] bytes, so that nobody can fill the memory of the phone. */
    private class Limited(s: java.io.InputStream, private var left: Int) : java.io.FilterInputStream(s) {
        override fun read(): Int = if (left <= 0) -1 else super.read().also { if (it >= 0) left-- }
        override fun read(b: ByteArray, off: Int, len: Int): Int = if (left <= 0) -1 else super.read(b, off, minOf(len, left)).also { if (it > 0) left -= it }
    }
}
