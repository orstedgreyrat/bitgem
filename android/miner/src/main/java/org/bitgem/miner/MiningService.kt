// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.os.BatteryManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import kotlinx.coroutines.flow.update
import kotlin.concurrent.thread

/**
 * Mines while the app is closed, as an Android foreground service with its notification. It checks the
 * charger, the screen and the heat of the phone every second, and pauses the engine when one says so.
 */
class MiningService : Service() {
    private lateinit var prefs: Prefs
    private lateinit var members: Members
    private var member = ""
    /** The validator's pool that this phone mines in; null: the open pool, together. */
    @Volatile private var pool: Pool? = null
    private var listAt = 0L
    @Volatile private var workAt = 0L
    private var connectedAt = 0L
    private var askedAt = 0L
    /** When the oldest share without an answer was sent, or 0. */
    @Volatile private var waitingSince = 0L
    private var engine: Engine? = null
    private var helper: Helper? = null
    private var wake: PowerManager.WakeLock? = null
    @Volatile private var running = true
    @Volatile private var work: Work? = null
    @Volatile private var newWork = false
    private var engineLight = false
    private var threads = 0
    private var paused = true
    private var hot = false
    private var helperTried = 0L
    private val rates = ArrayDeque<Pair<Long, Long>>()
    private var day = ""

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        prefs = Prefs(this)
        pool = chosen()
        members = Members(this, pool?.tag ?: "")
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CHANNEL, "Mining", NotificationManager.IMPORTANCE_LOW))
        val n = notification("Starting")
        if (Build.VERSION.SDK_INT >= 34) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE) else startForeground(1, n)
        wake = getSystemService(PowerManager::class.java).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "bitgem:mining")
        MinerState.log(pool?.let { "Mining started in the pool of ${it.title} · fee ${it.fee}%" } ?: "Mining started")
        thread(isDaemon = true, name = "mining") { while (running) { try { round() } catch (e: Exception) { MinerState.log("Problem: ${e.message}") }; Thread.sleep(1000) } }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int = START_STICKY

    override fun onDestroy() {
        running = false
        engine?.close(); engine = null
        helper?.close(); helper = null
        if (wake?.isHeld == true) wake?.release()
        MinerState.ui.update { it.copy(phase = Phase.Off, speed = 0.0, why = "") }
        MinerState.log("Mining stopped")
        super.onDestroy()
    }

    private fun chosen(): Pool? = if (prefs.inPool) prefs.pool else null

    /** Another pool, or the open one again: the work so far was for the old one. */
    private fun move(to: Pool?) {
        pool = to
        helper?.close(); helper = null
        engine?.found?.clear()
        members = Members(this, to?.tag ?: "")
        work = null; newWork = false; workAt = 0; waitingSince = 0; helperTried = 0; listAt = 0
        MinerState.ui.update { it.copy(work = null) }
        MinerState.log(if (to == null) "Mining together from now on" else "Joined the pool of ${to.title} · fee ${to.fee}%")
    }

    private fun round() {
        chosen().let { if (it?.tag != pool?.tag) move(it) }
        val battery = registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        val charging = (battery?.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) ?: 0) != 0
        val temp = (battery?.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, 0) ?: 0) / 10.0
        val screenOn = getSystemService(PowerManager::class.java).isInteractive
        val today = java.text.SimpleDateFormat("yyyyMMdd", java.util.Locale.US).format(java.util.Date())
        if (today != day) { day = today; MinerState.ui.update { it.copy(today = 0) } }
        if (temp >= prefs.pauseAbove && !hot) { hot = true; MinerState.log("Paused at ${temp.toInt()} °C") }
        if (hot && temp <= prefs.pauseAbove - Prefs.RESUME_BELOW) { hot = false; MinerState.log("Cool again at ${temp.toInt()} °C") }

        // The member that makes the work.
        val now = System.currentTimeMillis()
        helper?.let { h ->
            // A member that gives no work, or keeps the shares of this phone to itself, is left for another one.
            val why = when {
                workAt == 0L && now - connectedAt > 30_000 -> "${h.name} gave no work"
                workAt > 0 && now - workAt > 60_000 -> "${h.name} stopped giving work"
                waitingSince > 0 && now - waitingSince > 60_000 -> "${h.name} did not answer a share"
                else -> null
            }
            if (why != null) { MinerState.log("$why, trying another member"); members.bad(member); h.close(); helper = null; work = null; waitingSince = 0 }
            else if (workAt > 0 && now - askedAt > 600_000) { askedAt = now; h.askPeers() }
        }
        val inPool = pool
        if (inPool != null && helper == null) {
            members.learn(Pools.hostsOf(inPool.tag))
            if (now - listAt > 60_000) { listAt = now; val ask = listOf(prefs.helper); thread(isDaemon = true) { Pools.refresh(ask) } }
        }
        if (helper == null && now - helperTried > 3_000) {
            helperTried = now
            val a = members.next(if (inPool == null) prefs.helper else "")
            if (a == null) MinerState.ui.update { it.copy(why = "No pool member answers yet") }
            else {
                member = a; workAt = 0; connectedAt = now; askedAt = now; waitingSince = 0
                val host = Members.host(a)
                // What a member of the pool before still says does not count.
                fun old() = pool?.tag != inPool?.tag
                helper = Helper(host, Members.port(a), Prefs.NET, inPool?.tag ?: "", prefs.address,
                onWork = { w -> if (!old()) {
                    if (workAt == 0L) { members.good(a); MinerState.log("Mining through the pool member $a · " + if (w.peers == 0) "it is the only member so far" else "it knows ${w.peers} other member${if (w.peers == 1) "" else "s"}") }
                    workAt = System.currentTimeMillis(); work = w; newWork = true; MinerState.ui.update { it.copy(work = w) }
                } },
                onPeers = { list -> if (!old()) { val n = members.learn(list); if (n > 0) MinerState.log("Heard of $n more pool member${if (n == 1) "" else "s"} · ${members.count} known") } },
                onTook = { share, block, why, height -> if (!old()) {
                    waitingSince = 0
                    if (share) {
                        MinerState.ui.update { it.copy(today = it.today + 1) }
                        MinerState.event(Event("Share ${"%,d".format(height)}", "Taken by the pool · counts 6 h"))
                        MinerState.log("Share ${"%,d".format(height)} taken", true)
                    } else MinerState.log("Share refused: $why")
                    if (block) { MinerState.event(Event("Block", "Your share is a block · it pays every member")); MinerState.log("Your share is also a block", true) }
                } },
                onClosed = { why -> if (!old()) { MinerState.log(why); if (workAt == 0L) members.bad(a); work = null; helper = null; MinerState.ui.update { it.copy(work = null) } } })
            }
        }

        val blocked = when {
            prefs.chargingOnly && !charging -> Phase.Charger
            prefs.screenOffOnly && screenOn -> Phase.Screen
            hot -> Phase.Hot
            work == null -> Phase.Waiting
            else -> null
        }

        var e = engine
        if (e != null && (!e.alive || e.problem != null || engineLight != prefs.light)) {
            e.problem?.let { MinerState.log(it) }
            e.close(); e = null; engine = null
        }
        if (e == null && blocked != Phase.Charger && blocked != Phase.Hot) {
            engineLight = prefs.light
            threads = prefs.threads
            e = Engine(applicationInfo.nativeLibraryDir, engineLight, threads) {}
            engine = e
            paused = true
            MinerState.log(if (engineLight) "Preparing RandomX, 256 MB of memory" else "Preparing the RandomX dataset, 2.3 GB of memory")
        }
        if (e != null && threads != prefs.threads) { threads = prefs.threads; e.threads(threads); MinerState.log("Threads set to $threads") }

        var phase = blocked ?: Phase.Mining
        if (blocked != null) {
            if (!paused) { e?.pause(); paused = true; rates.clear() }
            if (wake?.isHeld == true) wake?.release()
        } else if (e != null) {
            val w = work!!
            if (paused || newWork) { newWork = false; paused = false; e.job(w.id, w.header, w.target) }
            if (wake?.isHeld == false) wake?.acquire(24 * 3600_000L)
            if (!e.ready) phase = Phase.Preparing
        }
        if (e != null) while (true) { val f = e.found.poll() ?: break; helper?.let { it.found(f); if (waitingSince == 0L) waitingSince = now } }

        rates.addLast(now to (e?.hashes ?: 0))
        while (rates.size > 2 && now - rates.first().first > 8000) rates.removeFirst()
        val speed = if (phase == Phase.Mining && rates.size > 1 && now - rates.first().first > 1500) maxOf(0.0, (rates.last().second - rates.first().second) * 1000.0 / (now - rates.first().first)) else 0.0
        val why = when (phase) {
            Phase.Charger -> "Waiting for the charger"
            Phase.Screen -> "Waiting for the screen to go off"
            Phase.Hot -> "Paused · phone is ${temp.toInt()} °C"
            Phase.Waiting -> pool?.let { p -> if (Pools.open.value?.none { it.tag == p.tag } == true) "The pool of ${p.title} is not open now" else "Waiting for the pool of ${p.title}" } ?: "Waiting for the pool member"
            Phase.Preparing -> "Preparing RandomX · ${e?.percent ?: 0}%"
            else -> "Mining${pool?.let { " in ${it.title}" } ?: ""} · ${if (charging) "charging" else "on battery"} · ${temp.toInt()} °C"
        }
        val old = MinerState.ui.value
        MinerState.ui.update { it.copy(phase = phase, why = why, speed = speed, percent = e?.percent ?: 0, temp = temp, charging = charging) }
        if (old.why != why || now / 1000 % 10 == 0L) getSystemService(NotificationManager::class.java).notify(1, notification(if (phase == Phase.Mining) "$why · ${"%,.0f".format(speed)} H/s" else why))
    }

    private fun notification(text: String): Notification {
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, CHANNEL).setSmallIcon(R.drawable.ic_stat_miner).setContentTitle("Bitgem Miner").setContentText(text).setContentIntent(open).setOngoing(true).build()
    }

    companion object {
        private const val CHANNEL = "mining"
        fun start(c: Context) { Prefs(c).wanted = true; c.startForegroundService(Intent(c, MiningService::class.java)) }
        fun stop(c: Context) { Prefs(c).wanted = false; c.stopService(Intent(c, MiningService::class.java)) }
    }
}
