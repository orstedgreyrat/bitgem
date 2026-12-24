// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import android.Manifest
import android.content.pm.PackageManager
import android.view.Gravity
import android.widget.FrameLayout
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

/** Scans the code of Bitgem Miner, shows what it asks for, and does it after the phone's screen lock. */
@Composable
internal fun MinerScreen(given: String?, back: () -> Unit) {
    val ui by WalletModel.ui.collectAsStateWithLifecycle()
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val unlock = rememberUnlock()
    var allowed by remember { mutableStateOf(context.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed = it }
    var link by remember { mutableStateOf<MinerLink?>(null) }
    var asks by remember { mutableStateOf<JSONObject?>(null) }
    var busy by remember { mutableStateOf<String?>(null) }
    var problem by remember { mutableStateOf<String?>(null) }
    var done by remember { mutableStateOf<Pair<String, String>?>(null) }

    fun join(text: String) {
        if (busy != null || link != null) return
        if (!MinerLink.isCode(text)) { problem = "This is not a code of Bitgem Miner."; return }
        busy = "Connecting to the PC…"; problem = null
        scope.launch {
            var l: MinerLink? = null
            try {
                val a = withContext(Dispatchers.IO) { l = MinerLink.open(text); l!!.ask(JSONObject().put("hello", 1)) }
                if (a.getString("net") != Vault.NET.chain) throw WalletException("That Bitgem Miner runs on another network than this wallet.")
                if (a.getString("what") == "bond" && a.getString("owner") != WalletModel.stakeAddress()) throw WalletException("That Bitgem Miner is connected to another wallet. Press Disconnect there, then connect this one.")
                link = l; asks = a
            } catch (e: Exception) { l?.close(); problem = e.message ?: "It did not work. Try again." }
            busy = null
        }
    }
    fun act(words: String, what: suspend () -> Pair<String, String>) {
        busy = words; problem = null
        scope.launch {
            try { done = withContext(Dispatchers.IO) { what() } }
            catch (e: Exception) { problem = e.message ?: "It did not work. Try again."; asks = null }
            link?.close(); link = null; busy = null
        }
    }
    DisposableEffect(Unit) { onDispose { link?.close() } }
    LaunchedEffect(given, ui.ready) { if (given != null && ui.ready) join(given) }

    Column(Modifier.fillMaxSize().padding(horizontal = 16.dp, vertical = 8.dp)) {
        val a = asks; val d = done; val b = busy
        when {
            d != null -> {
                Header("Bitgem Miner", back = back)
                Column(Modifier.weight(1f).fillMaxWidth(), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
                    Text(d.first, fontSize = 22.sp, fontWeight = FontWeight.Medium, textAlign = TextAlign.Center)
                    Text(d.second, color = Mute, style = small, textAlign = TextAlign.Center, modifier = Modifier.padding(top = 8.dp))
                }
                Primary("Done", onClick = back)
                Spacer(Modifier.height(12.dp))
            }
            b != null -> {
                Header("Bitgem Miner")
                Box(Modifier.weight(1f).fillMaxWidth(), contentAlignment = Alignment.Center) { Text(b, color = Mute, style = small) }
            }
            a != null && a.getString("what") == "connect" -> {
                Header("Connect to Bitgem Miner?", back = back)
                Column(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(12.dp)) {
                    Text("The PC gets this address of your wallet", color = Mute, style = small)
                    Text(WalletModel.stakeAddress(), style = small, fontFamily = FontFamily.Monospace, modifier = Modifier.padding(top = 4.dp))
                }
                Text("It gets no keys and cannot spend anything. To lock GEM for a validator, it asks you here again.", color = Mute, style = small, modifier = Modifier.padding(top = 12.dp))
                Spacer(Modifier.weight(1f))
                Primary("Connect") {
                    unlock("Connect to Bitgem Miner") {
                        val l = link
                        if (l != null) act("Connecting…") { l.ask(JSONObject().put("address", WalletModel.stakeAddress())); "Connected" to "Bitgem Miner has your address. Go on there." }
                    }
                }
                Spacer(Modifier.height(12.dp))
            }
            a != null -> {
                val o = remember(a) { BondOrder(a) }
                Column(Modifier.weight(1f).verticalScroll(rememberScrollState())) {
                    Header("Become a validator?", back = back)
                    Column(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(12.dp)) {
                        Kv("Lock", "${o.gems} · ${o.lock}", bold = true)
                        Kv("For signing fees", "10 GEM")
                        Kv("Commission", "${o.commission}%")
                        Kv("Name", o.name.ifEmpty { "None" })
                        Kv("At the end", if (o.renew) "Locks again" else "Becomes free")
                        Text("Validator address", color = Mute, style = small, modifier = Modifier.padding(top = 8.dp))
                        Text(o.owner, style = small, fontFamily = FontFamily.Monospace)
                        Text("Reward address", color = Mute, style = small, modifier = Modifier.padding(top = 8.dp))
                        Text(o.reward, style = small, fontFamily = FontFamily.Monospace)
                    }
                    Text("You can redeem at any time: it takes 7 days, and before the end of the lock it costs 5%. To redeem, open this wallet with its recovery words in Bitgem Wallet on a PC, under Stake.", color = Mute, style = small, modifier = Modifier.padding(top = 12.dp))
                    Text("The PC gets the validator's own keys. They sign blocks and pay the signing fees; they cannot move the locked GEM.", color = Mute, style = small, modifier = Modifier.padding(top = 8.dp, bottom = 12.dp))
                }
                Text("Available ${Amount.short(ui.available)} GEM", color = Mute, style = small, modifier = Modifier.padding(bottom = 8.dp))
                Primary("Lock ${o.gems}") {
                    unlock("Lock ${o.gems}") {
                        val l = link
                        if (l != null) act("Locking ${o.gems}…") {
                            if (WalletModel.bond(l, o)) "${o.gems} locked" to "Your PC has the validator's key. Signing begins about a day after the block."
                            else "Key given again" to "This validator had its GEM already. The PC watches for about 2 hours before it signs."
                        }
                    }
                }
                Spacer(Modifier.height(12.dp))
            }
            else -> {
                Header("Scan", back = back)
                Text("On the PC, open the Validator page of Bitgem Miner and press QR code.", color = Mute, style = small)
                Spacer(Modifier.height(12.dp))
                if (allowed) Box(Modifier.weight(1f).fillMaxWidth().clip(RoundedCornerShape(14.dp)).clipToBounds().background(Color.Black), contentAlignment = Alignment.Center) {
                    // The frame centres the picture and cuts off what is wider or higher than its place.
                    AndroidView({ c -> FrameLayout(c).apply { addView(ScannerView(c, ::join) { e -> problem = e }, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER)) } }, Modifier.fillMaxSize())
                } else Box(Modifier.weight(1f).fillMaxWidth(), contentAlignment = Alignment.Center) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally) {
                        Text("Bitgem Wallet needs the camera to read the code. No picture is kept or sent.", color = Mute, style = small, textAlign = TextAlign.Center, modifier = Modifier.padding(bottom = 16.dp))
                        Secondary("Allow the camera") { permission.launch(Manifest.permission.CAMERA) }
                    }
                }
                Text(problem ?: "", color = Bad, style = small, modifier = Modifier.padding(vertical = 12.dp).heightIn(min = 40.dp))
            }
        }
    }
}
