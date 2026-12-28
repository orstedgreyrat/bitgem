// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import org.json.JSONObject
import java.net.InetSocketAddress
import java.net.Socket
import kotlin.concurrent.thread

/** Work from the helper: the first 80 bytes of the header and the target, both in hex. */
data class Work(val id: String, val header: String, val target: String, val height: Long, val share: Long, val reward: Long, val part: Double, val day: Double, val peers: Int)

/**
 * A member of a pool that has a node and makes the work of this phone. The phone joins as a
 * light member: the member builds each block from its own node, with the share paying this phone's
 * address, and passes on the shares the phone finds. Lines of JSON, as between members. Every member
 * greets first with the pool it is in: `pool` is the tag of the one wanted, empty for the open pool.
 */
class Helper(
    private val host: String, private val port: Int, net: String, pool: String, address: String,
    private val onWork: (Work) -> Unit,
    private val onTook: (share: Boolean, block: Boolean, why: String, height: Long) -> Unit,
    private val onPeers: (List<String>) -> Unit,
    private val onClosed: (String) -> Unit,
) {
    private val socket = Socket()
    private var out: java.io.Writer? = null
    @Volatile var connected = false; private set
    /** Closed by this phone, which says why itself. */
    @Volatile private var closing = false
    val name get() = "$host:$port"

    init {
        thread(isDaemon = true, name = "helper") {
            var why = "The member closed the connection"
            try {
                socket.connect(InetSocketAddress(host, port), 10_000)
                socket.soTimeout = 120_000
                out = socket.getOutputStream().bufferedWriter()
                var asked = false
                socket.getInputStream().bufferedReader().forEachLine { line ->
                    val m = JSONObject(line)
                    when (m.optString("t")) {
                        "hello" -> if (m.optString("net") != (if (pool.isEmpty()) net else "$net/$pool")) { why = "$name is in another pool"; socket.close() }
                        else if (!asked) {
                            asked = true
                            send(JSONObject().put("t", "light").put("net", net).put("address", address))
                            send(JSONObject().put("t", "getpeers"))
                            connected = true
                        }
                        "work" -> onWork(Work(m.getString("id"), m.getString("header"), m.getString("target"), m.optLong("height"), m.optLong("share"), m.optLong("reward"), m.optDouble("part", 0.0), m.optDouble("day", 0.0), m.optInt("peers")))
                        "took" -> onTook(m.optBoolean("share"), m.optBoolean("block"), m.optString("why"), m.optLong("height"))
                        "peers" -> m.optJSONArray("list")?.let { l -> onPeers((0 until l.length()).map { l.getString(it) }) }
                        "refused" -> { why = "Refused: " + m.optString("why"); socket.close() }
                    }
                }
            } catch (e: Exception) {
                if (!connected && !socket.isConnected) why = "Cannot reach $host:$port"
            }
            connected = false
            if (!closing) onClosed(why)
        }
    }

    private fun send(m: JSONObject) {
        val w = out ?: return
        synchronized(w) { w.write(m.toString()); w.write("\n"); w.flush() }
    }

    fun found(f: Found) = thread(isDaemon = true) {
        try { send(JSONObject().put("t", "found").put("id", f.job).put("nonce", f.nonce).put("randomx", f.randomX)) } catch (_: java.io.IOException) { }
    }

    /** Asks again for the members this one knows. */
    fun askPeers() = thread(isDaemon = true) { try { send(JSONObject().put("t", "getpeers")) } catch (_: java.io.IOException) { } }

    fun close() = try { closing = true; socket.close() } catch (_: java.io.IOException) { }
}
