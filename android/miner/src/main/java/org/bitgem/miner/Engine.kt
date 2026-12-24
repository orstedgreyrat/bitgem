// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import java.io.File
import java.util.concurrent.ConcurrentLinkedQueue
import kotlin.concurrent.thread

/** A share or block that the engine found: the job, the nonce and hashRandomX in hex. */
data class Found(val job: String, val nonce: Long, val randomX: String)

/**
 * The mining engine bitgem-miner, the same program as on the PC, built for ARM64 and packed as
 * libbitgem_miner.so. It reads one command per line and answers by lines (see miner_main.cpp).
 */
class Engine(nativeDir: String, light: Boolean, threads: Int, private val told: () -> Unit) {
    private val process: Process
    private val input: java.io.Writer
    @Volatile var ready = false; private set
    @Volatile var percent = 0; private set
    @Volatile var hashes = 0L; private set
    @Volatile var problem: String? = null; private set
    val found = ConcurrentLinkedQueue<Found>()

    init {
        val program = File(nativeDir, "libbitgem_miner.so").path
        process = ProcessBuilder(if (light) listOf(program, "--light") else listOf(program)).start()
        input = process.outputStream.bufferedWriter()
        thread(isDaemon = true, name = "engine") {
            try { process.inputStream.bufferedReader().forEachLine { read(it.split(' ')) } } catch (_: java.io.IOException) { }
            if (problem == null) problem = "The mining engine has stopped."
            told()
        }
        threads(threads)
    }

    private fun read(p: List<String>) {
        when (p[0]) {
            "prepare" -> { ready = false; percent = maxOf(percent, p[1].toInt()); return }
            "ready" -> { ready = true; percent = 0 }
            "hashes" -> { hashes = p[1].toLong(); return }
            "found" -> found.add(Found(p[1], p[2].toLong(), p[3]))
            "error" -> problem = p.drop(1).joinToString(" ")
            else -> return
        }
        told()
    }

    private fun write(line: String) = synchronized(input) {
        try { input.write(line); input.write("\n"); input.flush() } catch (_: java.io.IOException) { }
    }

    fun threads(n: Int) = write("threads $n")
    fun job(id: String, header: String, target: String) = write("job $id $header $target")
    fun pause() = write("pause")
    val alive get() = process.isAlive

    fun close() {
        try { input.close() } catch (_: java.io.IOException) { }
        process.destroy()
    }
}
