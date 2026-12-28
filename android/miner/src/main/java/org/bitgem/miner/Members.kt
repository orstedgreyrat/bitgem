// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import android.content.Context

/**
 * The members of "Mine together" that this phone knows. It starts from the seeds and the member named in
 * Settings, learns more from every member it reaches, and moves on to another one when a member fails.
 * So the phone depends on no single computer: any member with a Bitgem node can make its work.
 * With [pool], the tag of a validator's pool, it knows the members of that pool only.
 */
class Members(context: Context, private val pool: String = "") {
    private val p = context.getSharedPreferences(if (pool.isEmpty()) "members" else "members-$pool", Context.MODE_PRIVATE)
    private val known = LinkedHashMap<String, Long>() // address -> when it last made work for this phone (ms)
    private val failedAt = HashMap<String, Long>()
    private val failures = HashMap<String, Int>()

    init {
        if (pool.isEmpty()) for (a in Prefs.SEEDS) known[a] = 0L
        p.all.forEach { (a, v) -> if (valid(a)) known[a] = (v as? Long) ?: 0L }
    }

    val count get() = synchronized(this) { known.size }

    /** Members named by another member. At most 50 at a time, as between members; the list keeps 500. */
    fun learn(list: List<String>): Int = synchronized(this) {
        var added = 0
        for (a in list.take(50)) if (valid(a) && !known.containsKey(a) && known.size < 500) { known[a] = 0L; added++ }
        added
    }

    fun good(a: String) = synchronized(this) {
        failures.remove(a); failedAt.remove(a)
        known[a] = System.currentTimeMillis()
        p.edit().putLong(a, known[a]!!).apply()
    }

    fun bad(a: String) = synchronized(this) {
        failedAt[a] = System.currentTimeMillis()
        failures[a] = (failures[a] ?: 0) + 1
    }

    /**
     * The member to try next: the one named in Settings first, then those that made work most recently, then the rest.
     * One that failed waits 30 s, then twice as long after every failure, up to an hour. The pool of a validator
     * may have a single member that can be reached, so there it waits two minutes at most.
     */
    fun next(preferred: String): String? = synchronized(this) {
        val now = System.currentTimeMillis()
        fun ready(a: String) = failedAt[a]?.let { now - it >= minOf(if (pool.isEmpty()) 3_600_000L else 120_000L, 30_000L shl minOf(7, (failures[a] ?: 1) - 1)) } ?: true
        if (valid(preferred) && ready(preferred)) return preferred
        known.entries.filter { ready(it.key) && it.key != preferred }.sortedByDescending { it.value }.firstOrNull()?.key
    }

    companion object {
        /** host:port, with an IPv6 host in brackets. */
        fun valid(a: String): Boolean {
            val i = a.lastIndexOf(':')
            if (i <= 0) return false
            val port = a.substring(i + 1).toIntOrNull() ?: return false
            return port in 1..65535 && a.substring(0, i).isNotBlank()
        }
        fun host(a: String) = a.substring(0, a.lastIndexOf(':')).removePrefix("[").removeSuffix("]")
        fun port(a: String) = a.substring(a.lastIndexOf(':') + 1).toInt()
    }
}
