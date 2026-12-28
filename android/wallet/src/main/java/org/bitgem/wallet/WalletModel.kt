// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import org.json.JSONObject
import java.security.SecureRandom

enum class Kind { Received, Sent, Mined }

class Activity(val kind: Kind, val tx: String, val address: String, val value: Long, val fee: Long, val time: Long,
               val confirmations: Int, val height: Int, val maturing: Boolean)

class Coin(val tx: String, val n: Int, val address: String, val value: Long, val height: Int, val maturing: Boolean)

data class Ui(
    /** The id of the wallet that this is about. */
    val wallet: String = "",
    val ready: Boolean = false,
    val loading: Boolean = true,
    val problem: String? = null,
    val available: Long = 0,
    val pending: Long = 0,
    val maturing: Long = 0,
    val height: Int = 0,
    val reward: Long = 0,
    /** ors per virtual byte: slow, normal, fast */
    val fees: Triple<Double, Double, Double> = Triple(1.0, 1.0, 1.0),
    val receive: String = "",
    /** The address of the vault, and what is in it. Empty while the network has no vaults yet. [available] is without it. */
    val vault: String = "",
    val vaultAvailable: Long = 0,
    val vaultPending: Long = 0,
    val activity: List<Activity> = emptyList(),
)

/** A payment ready to sign. [fee] is part of what leaves the wallet. */
class Payment(val address: String, val value: Long, val fee: Long, val rate: Double, val inputs: List<TxInput>, val outputs: List<TxOutput>, val usesChange: Boolean) {
    val total get() = value + fee
}

/** The wallet that is open while the app runs. One at a time: the others are only opened when the person chooses them. */
object WalletModel {
    private val _ui = MutableStateFlow(Ui())
    val ui: StateFlow<Ui> = _ui
    @Volatile private var current: OpenWallet? = null
    private val now get() = current ?: throw WalletException("No wallet is open.")

    /** Opens a wallet of this phone in place of the one that was open. */
    fun open(v: Vault) {
        if (current?.vault?.id == v.id) return
        current?.close()
        val w = OpenWallet(v) { me, change -> _ui.update { if (current === me) change(it) else it } }
        current = w
        _ui.value = Ui(wallet = v.id)
        w.start()
    }

    fun close() { current?.close(); current = null; _ui.value = Ui() }

    fun refreshSoon() { current?.refreshSoon() }
    fun state(a: Activity): String = current?.state(a) ?: ""
    fun plan(address: String, value: Long?, rate: Double, fromVault: Boolean = false): Payment = now.plan(address, value, rate, fromVault)
    fun send(p: Payment, note: String): String = now.send(p, note)
    fun stakeAddress(): String = now.stakeAddress()
    fun bond(link: MinerLink, o: BondOrder): Boolean = now.bond(link, o)

    /** Whole GEM that a validator of the open wallet has locked, also while the bond waits for its block. Throws when the server does not say. */
    fun locked(): Long = now.locked()
    var miner: Boolean?
        get() = now.vault.miner
        set(v) { now.vault.miner = v }

    /** New words for a new wallet: 24 words, 256 bits. */
    fun newEntropy(): ByteArray = ByteArray(32).also { SecureRandom().nextBytes(it) }
}

/**
 * One open wallet, as Core/WalletService.cs on the PC but with a server in place of the node:
 * it derives 100 addresses ahead on both chains, asks the server for their coins, and signs payments itself.
 * Its addresses and coins are its own, so an answer that comes after another wallet was opened cannot mix with that one.
 */
private class OpenWallet(val vault: Vault, private val tell: (OpenWallet, (Ui) -> Ui) -> Unit) {
    private companion object {
        const val AHEAD = 100
        const val MIN_CHANGE = 1000L
        /** The server takes 200 kB, and each coin needs 3.8 kB of signature and key; a bond adds up to 8 kB of records. */
        const val MAX_INPUTS = 50
        /** A coin of a vault needs 11.7 kB. */
        const val MAX_VAULT_INPUTS = 16
        const val VAULT_CHAIN = 2
        /** Validators that one wallet can have, one after the other. */
        const val VALIDATORS = 4
    }

    /** What was shown last about this wallet, also when another one is on the screen now. */
    @Volatile private var ui = Ui(wallet = vault.id)
    @Synchronized private fun show(change: (Ui) -> Ui) { ui = change(ui); val new = ui; tell(this) { new } }

    private val own = HashMap<String, Pair<Int, Int>>()
    private val chains = arrayOf(ArrayList<String>(), ArrayList<String>())
    private var coins: List<Coin> = emptyList()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var loop: Job? = null
    private val net get() = Vault.NET

    /** Derives the addresses (a second or two) and starts asking the server. */
    fun start() {
        loop = scope.launch {
            try { derive(0, vault.nextReceive + AHEAD); derive(1, vault.nextChange + AHEAD) }
            catch (e: Exception) { show { it.copy(loading = false, problem = "Cannot read the keys of this wallet: ${e.message}") }; return@launch }
            show { it.copy(ready = true, receive = chains[0][vault.nextReceive]) }
            while (isActive) { refresh(); delay(15_000) }
        }
    }

    fun close() { loop?.cancel() }

    private fun boxed(address: String) = own[address]?.first == VAULT_CHAIN

    /** Gives the wallet its vault once the chain is at the first block with vaults. */
    private fun openBox(height: Int) {
        if (height < net.vaultHeight || own.values.any { it.first == VAULT_CHAIN }) return
        if (vault.box.isEmpty()) {
            val entropy = vault.entropy()
            try { KeyTree(entropy).use { vault.box = Bech32m.encodeVault(net.hrp, it.vaultHash()) } } finally { entropy.wipe() }
        }
        own[vault.box] = VAULT_CHAIN to 0
    }

    fun refreshSoon() { scope.launch { refresh() } }

    private fun derive(chain: Int, count: Int) {
        if (chains[chain].size >= count) return
        val entropy = vault.entropy()
        try {
            KeyTree(entropy).use { keys ->
                for (i in chains[chain].size until count) {
                    val a = Bech32m.encode(net.hrp, keys.keyHash(chain, i))
                    chains[chain].add(a); own[a] = chain to i
                }
            }
        } finally { entropy.wipe() }
    }

    @Synchronized
    private fun refresh() {
        try {
            openBox(ui.height)
            val server = Server(vault.server); val all = chains[0] + chains[1]
            val box = own.entries.firstOrNull { it.value.first == VAULT_CHAIN }?.key
            // A server that was not updated does not know vaults: the other addresses still work then.
            var j = try { server.wallet(if (box == null) all else all + box) } catch (e: WalletException) { if (box == null || e.message?.startsWith(box) != true) throw e; server.wallet(all) }
            val height = j.getInt("height")
            if (box == null) { openBox(height); if (own.containsKey(vault.box)) j = runCatching { server.wallet(all + vault.box) }.getOrDefault(j) }
            // Addresses used: the next receive address is the first unused one.
            val used = j.getJSONArray("used")
            var receive = vault.nextReceive; var change = vault.nextChange
            for (k in 0 until used.length()) own[used.getString(k)]?.takeIf { it.first != VAULT_CHAIN }?.let { (c, i) -> if (c == 0) receive = maxOf(receive, i + 1) else change = maxOf(change, i + 1) }
            if (receive != vault.nextReceive || change != vault.nextChange) {
                vault.nextReceive = receive; vault.nextChange = change
                derive(0, receive + AHEAD); derive(1, change + AHEAD)
            }
            val sent = vault.sent
            val list = j.getJSONArray("coins")
            coins = (0 until list.length()).map { list.getJSONObject(it) }.map { Coin(it.getString("tx"), it.getInt("n"), it.getString("address"), it.getLong("value"), it.getInt("height"), it.getBoolean("maturing")) }
            val txs = j.getJSONArray("txs")
            val activity = (0 until txs.length()).mapNotNull { read(txs.getJSONObject(it)) }
            // A payment sent from here that is in a block is no longer waiting.
            val waiting = activity.filter { it.confirmations == 0 }.map { it.tx }.toSet()
            if (sent.any { it !in waiting }) vault.sent = sent.filter { it in waiting }.toSet()
            val f = j.getJSONObject("fees")
            show { it.copy(
                loading = false, problem = null, height = height, reward = j.getLong("reward"),
                available = coins.filter { c -> spendable(c) && !boxed(c.address) }.sumOf { c -> c.value },
                pending = coins.filter { c -> c.height < 0 && !spendable(c) && !c.maturing && !boxed(c.address) }.sumOf { c -> c.value },
                vault = if (own.containsKey(vault.box)) vault.box else "",
                vaultAvailable = coins.filter { c -> spendable(c) && boxed(c.address) }.sumOf { c -> c.value },
                vaultPending = coins.filter { c -> c.height < 0 && !spendable(c) && boxed(c.address) }.sumOf { c -> c.value },
                maturing = coins.filter { c -> c.maturing }.sumOf { c -> c.value },
                fees = Triple(maxOf(1.0, f.getDouble("slow")), maxOf(1.0, f.getDouble("normal")), maxOf(1.0, f.getDouble("fast"))),
                receive = chains[0][vault.nextReceive], activity = activity,
            ) }
        } catch (e: WalletException) {
            show { it.copy(loading = false, problem = e.message) }
        } catch (e: Exception) {
            show { it.copy(loading = false, problem = "The Bitgem server gave an answer this app cannot read.") }
        }
    }

    /** Coins in a block, and the change of payments sent from this phone. Others' waiting payments may still be taken back. */
    private fun spendable(c: Coin) = !c.maturing && (c.height >= 0 || c.tx in vault.sent)

    private fun read(t: JSONObject): Activity? {
        val ins = t.getJSONArray("ins"); val outs = t.getJSONArray("outs")
        var fromMe = 0L; var toMe = 0L; var toMeAddress = ""; var other = ""
        for (k in 0 until ins.length()) { val i = ins.getJSONObject(k); if (own.containsKey(i.optString("address"))) fromMe += i.getLong("value") }
        for (k in 0 until outs.length()) {
            val o = outs.getJSONObject(k); val a = o.optString("address")
            if (own.containsKey(a)) { toMe += o.getLong("value"); if (toMeAddress.isEmpty()) toMeAddress = a } else if (other.isEmpty()) other = a
        }
        val conf = t.getInt("confirmations"); val fee = t.getLong("fee")
        val kind = when { t.getBoolean("coinbase") -> Kind.Mined; fromMe > 0 -> Kind.Sent; else -> Kind.Received }
        var value = if (kind == Kind.Sent) fromMe - toMe - fee else toMe
        // Between the everyday addresses and the vault: what arrived on the other side.
        if (kind == Kind.Sent && other.isEmpty()) {
            val closed = (0 until ins.length()).any { boxed(ins.getJSONObject(it).optString("address")) }
            val over = (0 until outs.length()).map { outs.getJSONObject(it) }.filter { own.containsKey(it.optString("address")) && boxed(it.optString("address")) != closed }
            if (over.isNotEmpty()) { value = over.sumOf { it.getLong("value") }; toMeAddress = over[0].getString("address") }
        }
        if (value <= 0 && kind != Kind.Sent) return null
        return Activity(kind, t.getString("id"), if (kind == Kind.Sent) other.ifEmpty { toMeAddress } else toMeAddress, value, if (kind == Kind.Sent) fee else 0,
            t.getLong("time"), conf, t.getInt("height"), kind == Kind.Mined && conf < 100)
    }

    /** What the activity list says about a payment, as on the PC. */
    fun state(a: Activity): String {
        val need = Finality.blocks(a.value, ui.reward, vault.finalTimes)
        return when {
            a.maturing -> "Ready in ${maxOf(1, 101 - a.confirmations)} blocks"
            a.confirmations == 0 -> "Waiting for a block"
            a.kind == Kind.Mined -> "Confirmed"
            a.confirmations < need -> "${a.confirmations} of $need confirmations"
            else -> "Confirmed"
        }
    }

    /** Chooses coins and the fee, as PlanAsync on the PC. A null value sends everything. The vault pays alone, and only with [fromVault]. */
    fun plan(address: String, value: Long?, rate: Double, fromVault: Boolean = false): Payment {
        val to = Bech32m.read(address, net, ui.height); val toVault = Bech32m.isVault(address, net)
        fun pay(v: Long) = TxOutput(v, to, vault = toVault)
        val list = coins.filter { spendable(it) && boxed(it.address) == fromVault }.sortedByDescending { it.value }
            .map { TxInput(it.tx, it.n, it.value, Bech32m.read(it.address, net, ui.height), fromVault) }
        val perK = Math.ceil(rate * 1000).toLong()
        val most = if (fromVault) MAX_VAULT_INPUTS else MAX_INPUTS
        fun fee(inputs: Int, outputs: Int) = (Transaction.virtualSize(inputs, outputs, fromVault) * perK + 999) / 1000
        if (list.isEmpty()) throw WalletException(if (fromVault) "There is nothing to send in the vault yet." else "There is nothing to send in this wallet yet.")
        if (value == null) {
            val all = list.take(most)
            val f = fee(all.size, 1)
            val rest = all.sumOf { it.value } - f
            if (rest < MIN_CHANGE) throw WalletException("The balance is smaller than the network fee.")
            return Payment(address.trim(), rest, f, rate, all, listOf(pay(rest)), false)
        }
        if (value < MIN_CHANGE) throw WalletException("The smallest payment is ${Amount.format(MIN_CHANGE)} GEM.")
        var sum = 0L
        for (n in 1..minOf(list.size, most)) {
            sum += list[n - 1].value
            if (sum < value + fee(n, 1)) continue
            val inputs = list.take(n)
            val change = sum - value - fee(n, 2)
            if (change < MIN_CHANGE) return Payment(address.trim(), value, sum - value, rate, inputs, listOf(pay(value)), false)
            // What is left of a vault's coins goes back to the vault.
            val outputs = mutableListOf(pay(value), if (fromVault) TxOutput(change, list[0].keyHash, vault = true) else TxOutput(change, Bech32m.decode(chains[1][vault.nextChange], net)))
            if (SecureRandom().nextBoolean()) outputs.reverse() // do not show which output is the change
            return Payment(address.trim(), value, fee(n, 2), rate, inputs, outputs, !fromVault)
        }
        if (list.size > most && list.sumOf { it.value } > value) throw WalletException("This payment needs too many small coins at once. Send it in smaller parts.")
        throw WalletException("Not enough GEM. With the network fee this needs ${Amount.format(value + fee(list.size, 1))} GEM.")
    }

    /** Signs and sends. Returns the transaction id. */
    fun send(p: Payment, note: String): String {
        val entropy = vault.entropy()
        val raw = try {
            KeyTree(entropy).use { keys -> Transaction(p.inputs, p.outputs).sign { i -> if (i.vault) keys.vaultSeed() else { val (c, n) = own[Bech32m.encode(net.hrp, i.keyHash)]!!; keys.seed(c, n) } } }
        } finally { entropy.wipe() }
        val id = try { Server(vault.server).send(raw) }
        catch (e: WalletException) { throw WalletException("The network did not accept the payment, and no coins were sent. (${e.message})") }
        vault.sent = vault.sent + id
        if (note.isNotBlank()) vault.setNote(id, note.trim())
        if (p.usesChange) { vault.nextChange = vault.nextChange + 1; derive(1, vault.nextChange + AHEAD) }
        refreshSoon()
        return id
    }

    /** The address for bonds and their reward, the first one, as StakeOwner on the PC. */
    fun stakeAddress(): String = chains[0][0]

    /** The ids of the validators that this wallet can have: the SHA256 of their keys, last byte first as the node writes it. */
    private val validatorIds by lazy {
        val entropy = vault.entropy()
        try {
            KeyTree(entropy).use { keys -> (0 until VALIDATORS).map { n -> val s = keys.validatorSeed(0, n); try { sha256(Mldsa.publicKey(s)!!).reversedArray().hex() } finally { s.wipe() } } }
        } finally { entropy.wipe() }
    }

    fun locked(): Long {
        val list = Server(vault.server).validators()
        val gem = (0 until list.length()).map { list.getJSONObject(it) }.filter { it.getString("id") in validatorIds }.sumOf { it.getDouble("bond").toLong() }
        val (tx, sent, at) = vault.bond?.split(' ') ?: return gem
        if (gem > 0) { vault.bond = null; return gem }
        // A bond that was just sent is not in the list before its block, and the server may see it a little later.
        val waits = System.currentTimeMillis() - at.toLong() < 3_600_000 || ui.activity.any { it.tx == tx && it.confirmations == 0 }
        return if (waits) sent.toLong() else 0
    }

    /**
     * Makes this wallet a validator that signs on the PC behind [link]: the PC's node writes the scripts, this phone checks
     * where the GEM go, signs and sends. False when the bond was there already and the PC only got its keys again.
     */
    fun bond(link: MinerLink, o: BondOrder): Boolean {
        val owner = stakeAddress(); val hash = Bech32m.decode(owner, net)
        if (o.owner != owner) throw WalletException("This is not the validator address of this wallet.")
        val entropy = vault.entropy()
        try {
            KeyTree(entropy).use { keys ->
                for (n in 0 until VALIDATORS) {
                    val sign = keys.validatorSeed(0, n); val pay = keys.validatorSeed(1, n)
                    try {
                        val made = link.ask(JSONObject().put("sign", sign.hex()).put("pay", pay.hex()))
                        if (made.has("next")) continue
                        if (made.has("have")) return false
                        val lock = made.getString("lock").unhex(); val record = made.getString("record").unhex()
                        val named = if (made.has("name")) made.getString("name").unhex() else null
                        // Whatever the PC says: the GEM stay this wallet's own, the reward goes where this phone showed, and the records carry no GEM.
                        if (!BondOrder.names(record, hash, Bech32m.read(o.reward, net, ui.height), Bech32m.isVault(o.reward, net)) || !lock.contentEquals(BondOrder.lockScript(hash)) || record.firstOrNull() != 0x6a.toByte() || named != null && named.firstOrNull() != 0x6a.toByte())
                            throw WalletException("Bitgem Miner did not send a bond of this wallet. Nothing was locked.")
                        val outputs = mutableListOf(TxOutput(o.bond, hash, lock), TxOutput(0, hash, record))
                        if (named != null) outputs.add(TxOutput(0, hash, named))
                        outputs.add(TxOutput(BondOrder.FEES, sha256(Mldsa.publicKey(pay)!!)))
                        val tx = send(planBond(owner, outputs), "Stake: bond of a validator")
                        vault.bond = "$tx ${o.gem} ${System.currentTimeMillis()}"
                        try { link.ask(JSONObject().put("sent", 1)) }
                        catch (e: WalletException) { throw WalletException("The GEM are locked for your address, but the PC did not get the key. Scan its code again.") }
                        return true
                    } finally { sign.wipe(); pay.wipe() }
                }
            }
        } finally { entropy.wipe() }
        throw WalletException("This wallet cannot be a validator any more. Make a new wallet for it.")
    }

    /** The network takes a bond only with a coin of the validator address in the same payment; without one a little GEM goes there first. */
    private fun planBond(owner: String, outputs: List<TxOutput>): Payment {
        refresh()
        val rate = ui.fees.second
        val value = outputs.sumOf { it.value }
        fun ready(it: Coin) = spendable(it) && !boxed(it.address)
        fun first() = coins.filter { spendable(it) && it.address == owner }.maxByOrNull { it.value }
        if (coins.filter { ready(it) }.sumOf { it.value } < value + Amount.COIN / 10) throw WalletException("Not enough GEM. A validator needs ${Amount.format(value + Amount.COIN / 10)} GEM with the fees.")
        if (first() == null) {
            send(plan(owner, Amount.COIN / 100, rate), "Stake: a little GEM for the validator address")
            for (i in 0 until 15) { Thread.sleep(1000); refresh(); if (first() != null) break }
        }
        val mine = first() ?: throw WalletException("The validator address has no GEM yet. Try again in a moment.")
        val list = (listOf(mine) + coins.filter { ready(it) && it !== mine }.sortedByDescending { it.value }).map { TxInput(it.tx, it.n, it.value, Bech32m.decode(it.address, net)) }
        val perK = Math.ceil(rate * 1000).toLong()
        val extra = outputs.sumOf { o -> o.raw?.let { it.size + (if (it.size < 253) 1L else 3L) + 8 - 43 } ?: 0L }
        var sum = 0L
        for (n in 1..minOf(list.size, MAX_INPUTS)) {
            sum += list[n - 1].value
            val fee = ((Transaction.virtualSize(n, outputs.size + 1) + extra) * perK + 999) / 1000
            val change = sum - value - fee
            if (change < MIN_CHANGE) continue
            return Payment(owner, value, fee, rate, list.take(n), outputs + TxOutput(change, Bech32m.decode(chains[1][vault.nextChange], net)), true)
        }
        throw WalletException("This wallet has too little GEM, or in too many small coins. Send yourself the GEM in one payment first.")
    }
}
