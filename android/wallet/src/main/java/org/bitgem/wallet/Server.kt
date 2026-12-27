// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL

/** A Bitgem Explorer started with --wallet-api (Explorer/WalletApi.cs). It sees the addresses; the keys stay here. */
class Server(private val base: String) {

    fun wallet(addresses: List<String>): JSONObject = post("/api/wallet", JSONObject().put("addresses", JSONArray(addresses)))

    /** Sends a signed payment. Returns its id, or throws [WalletException] with the reason the network gave. */
    fun send(raw: ByteArray): String = post("/api/send", JSONObject().put("hex", raw.hex())).getString("id")

    /** The validators whose GEM are locked: they leave this list when their GEM are taken back. Each has the id of its key. */
    fun validators(): JSONArray = ask("/api/validators", null).getJSONArray("validators")

    private fun post(path: String, body: JSONObject) = ask(path, body)

    private fun ask(path: String, body: JSONObject?): JSONObject {
        val c = URL(base.trimEnd('/') + path).openConnection() as HttpURLConnection
        try {
            c.connectTimeout = 8000; c.readTimeout = 15000
            if (body != null) {
                c.requestMethod = "POST"; c.doOutput = true
                c.setRequestProperty("Content-Type", "application/json")
                c.outputStream.use { it.write(body.toString().toByteArray()) }
            }
            val ok = c.responseCode in 200..299
            val text = (if (ok) c.inputStream else c.errorStream)?.use { it.readBytes().toString(Charsets.UTF_8) } ?: ""
            if (!ok) throw WalletException(runCatching { JSONObject(text).getString("error") }.getOrDefault("The server answered ${c.responseCode}"))
            return JSONObject(text)
        } catch (e: IOException) {
            throw WalletException("Cannot reach the Bitgem server ($base).")
        } finally { c.disconnect() }
    }
}
