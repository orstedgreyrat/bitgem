// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.wallet

import android.app.Activity as AndroidActivity
import android.app.KeyguardManager
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.List
import androidx.compose.material.icons.filled.ArrowDropDown
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Share
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlin.math.roundToInt

// The colours of Bitgem Wallet on the PC (light).
private val Win = Color(0xFFF5F8F6)
internal val Card = Color.White
internal val Ink = Color(0xFF13211B)
internal val Mute = Color(0xFF54655D)
internal val Line = Color(0xFFD5DFD9)
internal val Brand = Color(0xFF0B6B4A)
private val Soft = Color(0xFFD9EEE4)
private val Nav = Color(0xFFEAF0EC)
private val WarnBack = Color(0xFFFDF0D2)
private val WarnInk = Color(0xFF694600)
internal val Bad = Color(0xFFA3262F)

internal val small = TextStyle(fontSize = 14.sp, lineHeight = 20.sp)

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Recovery words and balances stay out of screenshots and the list of recent apps.
        if (!BuildConfigShots.allow(this)) window.setFlags(WindowManager.LayoutParams.FLAG_SECURE, WindowManager.LayoutParams.FLAG_SECURE)
        RecoveryWords.list = assets.open("english.txt").bufferedReader().readLines().map { it.trim() }.filter { it.isNotEmpty() }
        if (BuildConfigShots.allow(this) && intent.getBooleanExtra("selftest", false)) Thread { SelfTest.run() }.start()
        val wallets = Wallets(this)
        // Only for tests of debug builds on an emulator: another network and server, and a code without the camera.
        if (BuildConfigShots.allow(this) && android.os.Build.HARDWARE == "ranchu") {
            if (intent.getStringExtra("net") == "regtest") Vault.NET = Network.Local
            Network.practiceVaultHeight = intent.getIntExtra("vaults", 0)
            intent.getStringExtra("server")?.let { Vault(this, Vault.FIRST).server = it }
            testCode = intent.getStringExtra("link")
        }
        setContent {
            MaterialTheme(colorScheme = lightColorScheme(primary = Brand, background = Win, surface = Card, onSurface = Ink)) {
                var open by remember { mutableStateOf(wallets.open) }
                Surface(Modifier.fillMaxSize(), color = Win, contentColor = Ink) {
                    Box(Modifier.safeDrawingPadding()) {
                        val vault = open
                        if (vault == null) Welcome { open = wallets.add(it) }
                        else key(vault.id) {
                            remember { WalletModel.open(vault) } // before the first look at its state
                            App(vault, wallets, choose = { wallets.choose(it); open = it }) { WalletModel.close(); wallets.forget(vault); open = wallets.open }
                        }
                    }
                }
            }
        }
    }
}

/** Only for tests: the text of a code, as if it was scanned. */
private var testCode: String? = null

/** Screenshots are allowed only in debug builds, for the tests. */
private object BuildConfigShots {
    fun allow(context: Context) = context.applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0
}

/** Asks for the phone's screen lock before sending or showing the words, if the phone has one. */
@Composable
internal fun rememberUnlock(): (String, () -> Unit) -> Unit {
    val context = LocalContext.current
    var then by remember { mutableStateOf<(() -> Unit)?>(null) }
    val launcher = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { r ->
        if (r.resultCode == AndroidActivity.RESULT_OK) then?.invoke()
        then = null
    }
    return { title, action ->
        val km = context.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager
        @Suppress("DEPRECATION")
        val intent: Intent? = if (km.isDeviceSecure) km.createConfirmDeviceCredentialIntent(title, "Bitgem Wallet") else null
        if (intent == null) action() else { then = action; launcher.launch(intent) }
    }
}

// ---------------------------------------------------------------- start: a new wallet or recovery words

/** With [back] it adds a wallet to those that are here already. */
@Composable
private fun Welcome(back: (() -> Unit)? = null, done: (ByteArray) -> Unit) {
    var step by remember { mutableStateOf("start") }
    var entropy by remember { mutableStateOf<ByteArray?>(null) }
    BackHandler(step != "start" || back != null) { if (step == "start") back?.invoke() else step = if (step == "check") "words" else "start" }
    fun save(e: ByteArray) { try { done(e) } finally { e.wipe() } }
    if (step == "start" && back != null) Column(Modifier.fillMaxSize().padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Add a wallet", back = back)
        Text("Your other wallets stay on this phone. Each wallet has recovery words of its own.", color = Mute, style = small)
        Spacer(Modifier.height(20.dp))
        Primary("Create a new wallet") { entropy = WalletModel.newEntropy(); step = "words" }
        Spacer(Modifier.height(10.dp))
        Secondary("I have recovery words") { step = "restore" }
    }
    else when (step) {
        "start" -> Column(Modifier.fillMaxSize().padding(24.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
            Image(painterResource(R.drawable.gem_logo), null, Modifier.size(96.dp))
            Text("Bitgem Wallet", fontSize = 24.sp, fontWeight = FontWeight.Medium, modifier = Modifier.padding(top = 16.dp))
            Text(Vault.NET.label, color = Mute, style = small)
            Spacer(Modifier.height(36.dp))
            Primary("Create a new wallet") { entropy = WalletModel.newEntropy(); step = "words" }
            Spacer(Modifier.height(10.dp))
            Secondary("I have recovery words") { step = "restore" }
        }
        "words" -> ShowWords(RecoveryWords.fromEntropy(entropy!!), "Write down these 24 words",
            "They are the only way to get this wallet back if you lose the phone. Anyone who sees them can take its coins. Keep them on paper, not in a photo.",
            "I wrote them down", back = { step = "start" }) { step = "check" }
        "check" -> CheckWords(RecoveryWords.fromEntropy(entropy!!), back = { step = "words" }) { save(entropy!!) }
        "restore" -> Restore(back = { step = "start" }) { e -> save(e) }
    }
}

@Composable
private fun ShowWords(words: List<String>, title: String, text: String, button: String, back: () -> Unit, next: () -> Unit) {
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header(title, back = back)
        Text(text, color = Mute, style = small)
        Spacer(Modifier.height(12.dp))
        Row(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(12.dp)) {
            for (col in 0 until 2) Column(Modifier.weight(1f)) {
                for (i in col * words.size / 2 until (col + 1) * words.size / 2) Row(Modifier.padding(vertical = 4.dp)) {
                    Text("${i + 1}", color = Mute, style = small, modifier = Modifier.width(28.dp))
                    Text(words[i], style = small, fontFamily = FontFamily.Monospace, fontWeight = FontWeight.Medium)
                }
            }
        }
        Spacer(Modifier.height(20.dp))
        Primary(button, onClick = next)
        Spacer(Modifier.height(16.dp))
    }
}

@Composable
private fun CheckWords(words: List<String>, back: () -> Unit, done: () -> Unit) {
    val ask = remember { words.indices.shuffled().take(3).sorted() }
    val typed = remember { mutableStateListOf("", "", "") }
    var wrong by remember { mutableStateOf(false) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Check your words", back = back)
        Text("Type these words from your paper, so we know it is right.", color = Mute, style = small)
        ask.forEachIndexed { k, i ->
            Label("Word ${i + 1}")
            Field(typed[k], { typed[k] = it.trim().lowercase(); wrong = false })
        }
        if (wrong) Text("One of the words is not right. Look at your paper again.", color = Bad, style = small, modifier = Modifier.padding(top = 8.dp))
        Spacer(Modifier.height(20.dp))
        Primary("Make the wallet") { if (ask.indices.all { typed[it] == words[ask[it]] }) done() else wrong = true }
    }
}

@Composable
private fun Restore(back: () -> Unit, done: (ByteArray) -> Unit) {
    var text by remember { mutableStateOf("") }
    var problem by remember { mutableStateOf<String?>(null) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Recovery words", back = back)
        Text("Type the 12 or 24 words of your wallet, with spaces between them. The same words open the same wallet as Bitgem Wallet on a PC.", color = Mute, style = small)
        Spacer(Modifier.height(12.dp))
        BasicTextField(text, { text = it; problem = null }, textStyle = TextStyle(fontSize = 15.sp, fontFamily = FontFamily.Monospace, color = Ink, lineHeight = 24.sp),
            keyboardOptions = KeyboardOptions(autoCorrectEnabled = false, keyboardType = KeyboardType.Password),
            modifier = Modifier.fillMaxWidth().heightIn(min = 140.dp).border(BorderStroke(1.dp, Line), RoundedCornerShape(8.dp)).background(Card, RoundedCornerShape(8.dp)).padding(12.dp))
        problem?.let { Text(it, color = Bad, style = small, modifier = Modifier.padding(top = 8.dp)) }
        Spacer(Modifier.height(20.dp))
        Primary("Open the wallet") { try { done(RecoveryWords.toEntropy(text)) } catch (e: WalletException) { problem = e.message } }
    }
}

// ---------------------------------------------------------------- the wallet

@Composable
private fun App(vault: Vault, wallets: Wallets, choose: (Vault) -> Unit, forget: () -> Unit) {
    var tab by remember { mutableStateOf("home") }
    var page by remember { mutableStateOf(if (testCode != null) "miner" else "") }
    BackHandler(page.isNotEmpty() || tab != "home") { if (page.isNotEmpty()) page = "" else tab = "home" }
    Column(Modifier.fillMaxSize()) {
        Box(Modifier.weight(1f)) {
            when {
                page == "send" -> SendScreen(back = { page = "" })
                page == "receive" -> ReceiveScreen(back = { page = "" })
                page == "wallets" -> WalletsScreen(vault, wallets.all, choose = { if (it.id == vault.id) page = "" else choose(it) }, add = { page = "add" }, back = { page = "" })
                page == "add" -> Welcome(back = { page = "wallets" }) { val v = wallets.add(it); if (v.id == vault.id) page = "" else choose(v) }
                page == "miner" -> MinerScreen(testCode, back = { testCode = null; page = "" })
                tab == "home" -> HomeScreen(vault, send = { page = "send" }, receive = { page = "receive" }, scan = { page = "miner" }, wallets = { page = "wallets" })
                tab == "activity" -> ActivityScreen(vault)
                else -> SettingsScreen(vault, wallets = { page = "wallets" }, forget)
            }
        }
        HorizontalDivider(color = Line)
        Row(Modifier.fillMaxWidth().background(Nav).height(64.dp)) {
            NavItem("Home", Icons.Filled.Home, tab == "home", Modifier.weight(1f)) { tab = "home"; page = "" }
            NavItem("Activity", Icons.AutoMirrored.Filled.List, tab == "activity", Modifier.weight(1f)) { tab = "activity"; page = "" }
            NavItem("Settings", Icons.Filled.Settings, tab == "settings", Modifier.weight(1f)) { tab = "settings"; page = "" }
        }
    }
}

@Composable
private fun NavItem(label: String, icon: ImageVector, on: Boolean, modifier: Modifier, onClick: () -> Unit) {
    Column(modifier.fillMaxHeight().clickable(onClick = onClick), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
        Icon(icon, null, tint = if (on) Brand else Mute, modifier = Modifier.size(24.dp))
        Text(label, color = if (on) Brand else Mute, fontSize = 13.sp, fontWeight = if (on) FontWeight.Medium else FontWeight.Normal)
    }
}

@Composable
private fun HomeScreen(vault: Vault, send: () -> Unit, receive: () -> Unit, scan: () -> Unit, wallets: () -> Unit) {
    val ui by WalletModel.ui.collectAsStateWithLifecycle()
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Row(Modifier.fillMaxWidth().height(52.dp), verticalAlignment = Alignment.CenterVertically) {
            Row(Modifier.weight(1f).padding(end = 8.dp).clip(RoundedCornerShape(10.dp)).clickable(onClickLabel = "Change wallet", onClick = wallets).padding(vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
                Image(painterResource(R.drawable.gem_logo), null, Modifier.size(40.dp))
                Column(Modifier.weight(1f, fill = false).padding(start = 10.dp)) {
                    Text(vault.name, fontWeight = FontWeight.Medium, fontSize = 16.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text(Vault.NET.label, color = Mute, style = small)
                }
                Icon(Icons.Filled.ArrowDropDown, null, tint = Ink, modifier = Modifier.padding(start = 4.dp).size(24.dp))
            }
            Secondary("Scan", Modifier.width(88.dp), onClick = scan)
        }
        Spacer(Modifier.height(10.dp))
        Column(Modifier.fillMaxWidth().height(200.dp).clip(RoundedCornerShape(16.dp)).background(Brand).padding(horizontal = 18.dp, vertical = 16.dp)) {
            Row(Modifier.fillMaxWidth()) {
                Text("Available", color = Color.White, style = small, modifier = Modifier.weight(1f))
                if (ui.maturing > 0) Text(buildAnnotatedString { append("Maturing "); withStyle(SpanStyle(fontWeight = FontWeight.Medium)) { append(Amount.short(ui.maturing)) } }, color = Color.White, style = small)
            }
            val whole = Amount.short(ui.available)
            Text(buildAnnotatedString {
                append(whole.substringBefore('.'))
                withStyle(SpanStyle(fontSize = 22.sp, fontWeight = FontWeight.Normal)) { append("." + whole.substringAfter('.') + " GEM") }
            }, color = Color.White, fontSize = 38.sp, fontWeight = FontWeight.Medium, lineHeight = 46.sp)
            if (ui.pending > 0) Text("${Amount.short(ui.pending)} GEM waiting for a block", color = Color.White.copy(alpha = 0.85f), style = small)
            Spacer(Modifier.weight(1f))
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                CardButton("Send", Modifier.weight(1f), send)
                CardButton("Receive", Modifier.weight(1f), receive)
            }
        }
        ui.problem?.let { Note(it, top = 12.dp) }
        Text("Coins", fontWeight = FontWeight.Medium, fontSize = 16.sp, modifier = Modifier.padding(top = 20.dp, bottom = 4.dp))
        Row(Modifier.fillMaxWidth().height(64.dp), verticalAlignment = Alignment.CenterVertically) {
            Image(painterResource(R.drawable.gem_logo), null, Modifier.size(36.dp))
            Column(Modifier.weight(1f).padding(start = 12.dp)) { Text("Bitgem", fontWeight = FontWeight.Medium, style = small); Text("GEM", color = Mute, style = small) }
            Text(if (ui.loading) "…" else Amount.short(ui.available + ui.pending), fontWeight = FontWeight.Medium, style = small)
        }
        if (ui.vaultAvailable + ui.vaultPending > 0) Row(Modifier.fillMaxWidth().height(64.dp), verticalAlignment = Alignment.CenterVertically) {
            Image(painterResource(R.drawable.gem_logo), null, Modifier.size(36.dp))
            Column(Modifier.weight(1f).padding(start = 12.dp)) { Text("Vault", fontWeight = FontWeight.Medium, style = small); Text(brief(ui.vault), color = Mute, style = small) }
            Text(Amount.short(ui.vaultAvailable + ui.vaultPending), fontWeight = FontWeight.Medium, style = small)
        }
    }
}

/** The everyday addresses or the vault. */
@Composable
private fun Which(vault: Boolean, choose: (Boolean) -> Unit) = Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
    listOf(false to "Everyday", true to "Vault").forEach { (v, name) ->
        val on = v == vault
        Column(Modifier.weight(1f).clip(RoundedCornerShape(8.dp)).background(if (on) Soft else Card).border(if (on) 2.dp else 1.dp, if (on) Brand else Line, RoundedCornerShape(8.dp)).clickable { choose(v) }.padding(vertical = 8.dp),
            horizontalAlignment = Alignment.CenterHorizontally) {
            Text(name, style = small)
            Text("${Vault.NET.hrp}${if (v) 2 else 1}z…", color = Mute, style = small)
        }
    }
}

/** The wallets on this phone: a tap opens one. */
@Composable
private fun WalletsScreen(open: Vault, all: List<Vault>, choose: (Vault) -> Unit, add: () -> Unit, back: () -> Unit) {
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Wallets", back = back)
        all.forEach { v ->
            val on = v.id == open.id
            Row(Modifier.fillMaxWidth().clickable { choose(v) }.padding(vertical = 14.dp), verticalAlignment = Alignment.CenterVertically) {
                Image(painterResource(R.drawable.gem_logo), null, Modifier.size(34.dp))
                Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
                    Text(v.name, fontWeight = FontWeight.Medium, fontSize = 16.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text(if (on) "Open now" else "Tap to open", color = if (on) Brand else Mute, style = small)
                }
                if (on) Icon(Icons.Filled.Check, null, tint = Brand, modifier = Modifier.size(24.dp))
            }
            HorizontalDivider(color = Line)
        }
        Spacer(Modifier.height(20.dp))
        Primary("Add a wallet", onClick = add)
        Spacer(Modifier.height(16.dp))
    }
}

@Composable
private fun CardButton(text: String, modifier: Modifier, onClick: () -> Unit) =
    Box(modifier.clip(RoundedCornerShape(10.dp)).background(Color.White).clickable(onClick = onClick).padding(vertical = 12.dp), contentAlignment = Alignment.Center) {
        Text(text, color = Brand, fontWeight = FontWeight.Medium, fontSize = 16.sp)
    }

private enum class Speed(val label: String, val arrives: String) { Slow("Slow", "in about 30 min"), Normal("Normal", "in about 10 min"), Fast("Fast", "in about 5 min") }

private fun rateOf(ui: Ui, s: Speed) = when (s) { Speed.Slow -> ui.fees.first; Speed.Normal -> ui.fees.second; Speed.Fast -> ui.fees.third }
private fun rateText(r: Double) = if (r >= 10 || r == Math.floor(r)) "%,.0f".format(r) else "%.1f".format(r)

@Composable
private fun SendScreen(back: () -> Unit) {
    val ui by WalletModel.ui.collectAsStateWithLifecycle()
    var to by remember { mutableStateOf("") }
    var amount by remember { mutableStateOf("") }
    var all by remember { mutableStateOf(false) }
    var speed by remember { mutableStateOf(Speed.Normal) }
    var review by remember { mutableStateOf<Payment?>(null) }
    var sent by remember { mutableStateOf(false) }
    var problem by remember { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    val unlock = rememberUnlock()
    val scope = rememberCoroutineScope()
    val rate = rateOf(ui, speed)
    var fromVault by remember { mutableStateOf(false) }
    val has = if (fromVault) ui.vaultAvailable else ui.available
    // Planned again whenever something changes, so the fee and total shown are those that will be signed.
    val plan: Result<Payment>? = remember(to, amount, all, rate, has, fromVault) {
        if (to.isBlank() || (!all && amount.isBlank())) null
        else runCatching { WalletModel.plan(to, if (all) null else Amount.parse(amount), rate, fromVault) }
    }
    BackHandler(review != null && !sent) { review = null }
    val p = review
    when {
        sent && p != null -> Column(Modifier.fillMaxSize().padding(24.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
            Text("${Amount.short(p.value)} GEM sent", fontSize = 22.sp, fontWeight = FontWeight.Medium)
            Text("It arrives ${speed.arrives}. You can follow it in Activity.", color = Mute, style = small, textAlign = TextAlign.Center, modifier = Modifier.padding(top = 8.dp))
            Spacer(Modifier.height(28.dp))
            Primary("Done", onClick = back)
        }
        p != null -> Column(Modifier.fillMaxSize().padding(horizontal = 16.dp, vertical = 8.dp)) {
            Header("Review payment", back = { review = null })
            Column(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(12.dp)) {
                Text("To", color = Mute, style = small)
                Text(p.address, style = small, fontFamily = FontFamily.Monospace)
                Spacer(Modifier.height(10.dp))
                if (ui.vaultAvailable > 0) Kv("From", if (fromVault) "Vault" else "Everyday")
                Kv("Amount", "${Amount.format(p.value)} GEM")
                Kv("Fee", "${"%,d".format(p.fee)} ors")
                Kv("Total", "${Amount.format(p.total)} GEM", bold = true)
            }
            problem?.let { Text(it, color = Bad, style = small, modifier = Modifier.padding(top = 10.dp)) }
            Spacer(Modifier.weight(1f))
            Primary(if (busy) "Sending…" else "Send ${Amount.short(p.value)} GEM") {
                if (busy) return@Primary
                unlock("Send ${Amount.short(p.value)} GEM") {
                    busy = true; problem = null
                    scope.launch {
                        try { withContext(Dispatchers.IO) { WalletModel.send(p, "") }; sent = true } catch (e: Exception) { problem = e.message }
                        busy = false
                    }
                }
            }
            Spacer(Modifier.height(12.dp))
        }
        else -> Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
            Header("Send GEM", back = back)
            if (ui.vaultAvailable + ui.vaultPending > 0) {
                Label("From", top = 0.dp)
                Which(fromVault) { fromVault = it; all = false }
            }
            Label("To", top = if (ui.vaultAvailable + ui.vaultPending > 0) 14.dp else 0.dp)
            Field(to, { to = it.trim() }, placeholder = "${Vault.NET.hrp}1z…")
            Label("Amount")
            Row(Modifier.fillMaxWidth().border(BorderStroke(1.dp, Line), RoundedCornerShape(8.dp)).background(Card, RoundedCornerShape(8.dp)).padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                BasicTextField(if (all) plan?.getOrNull()?.let { Amount.format(it.value).replace(",", "") } ?: "" else amount, { amount = it; all = false }, singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal), textStyle = TextStyle(fontSize = 17.sp, fontWeight = FontWeight.Medium, color = Ink),
                    modifier = Modifier.weight(1f).padding(vertical = 12.dp))
                Text("GEM", color = Mute, style = small, modifier = Modifier.padding(horizontal = 8.dp))
                Text("Max", color = Brand, fontWeight = FontWeight.Medium, style = small, modifier = Modifier.clickable { all = true }.padding(vertical = 12.dp, horizontal = 4.dp))
            }
            Text("Available ${Amount.short(has)} GEM", color = Mute, style = small, modifier = Modifier.padding(top = 4.dp))
            if (fromVault) Text("A payment from the vault has two signatures. Its fee is about three times as high, and signing takes a few seconds.", color = Mute, style = small, modifier = Modifier.padding(top = 4.dp))
            Label("Fee")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Speed.entries.forEach { s ->
                    val on = s == speed
                    Column(Modifier.weight(1f).clip(RoundedCornerShape(8.dp)).background(if (on) Soft else Card).border(if (on) 2.dp else 1.dp, if (on) Brand else Line, RoundedCornerShape(8.dp)).clickable { speed = s }.padding(vertical = 8.dp),
                        horizontalAlignment = Alignment.CenterHorizontally) {
                        Text(s.label, style = small)
                        Text("${rateText(rateOf(ui, s))} ors/vB", color = Mute, style = small)
                    }
                }
            }
            val ok = plan?.getOrNull()
            Column(Modifier.padding(top = 14.dp).fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(horizontal = 12.dp, vertical = 8.dp)) {
                Kv("Fee", if (ok == null) "–" else "${"%,d".format(ok.fee)} ors")
                Kv("Arrives", speed.arrives)
                Kv("Total", if (ok == null) "–" else "${Amount.format(ok.total)} GEM", bold = true)
            }
            plan?.exceptionOrNull()?.let { Text(it.message ?: "", color = Bad, style = small, modifier = Modifier.padding(top = 8.dp)) }
            Spacer(Modifier.height(20.dp))
            Primary("Review", enabled = ok != null) { review = ok; problem = null }
            Spacer(Modifier.height(16.dp))
        }
    }
}

@Composable
private fun ReceiveScreen(back: () -> Unit) {
    val ui by WalletModel.ui.collectAsStateWithLifecycle()
    val context = LocalContext.current
    var vault by remember { mutableStateOf(false) }
    val address = if (vault) ui.vault else ui.receive
    var copied by remember(address) { mutableStateOf(false) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Receive GEM", back = back)
        if (ui.vault.isNotEmpty()) { Which(vault) { vault = it }; Spacer(Modifier.height(12.dp)) }
        Column(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(14.dp)).background(Card, RoundedCornerShape(14.dp)).padding(vertical = 20.dp, horizontal = 16.dp), horizontalAlignment = Alignment.CenterHorizontally) {
            if (address.isNotEmpty()) Qr(address, Modifier.size(240.dp))
            Text(address.chunked((address.length + 1) / 2).joinToString("\n"), fontFamily = FontFamily.Monospace, fontSize = 14.sp, lineHeight = 22.sp, textAlign = TextAlign.Center, modifier = Modifier.padding(top = 16.dp))
        }
        Row(Modifier.padding(top = 12.dp), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Secondary(if (copied) "Copied" else "Copy", Modifier.weight(1f), icon = { CopyIcon() }) {
                (context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager).setPrimaryClip(ClipData.newPlainText("GEM address", address)); copied = true
            }
            Secondary("Share", Modifier.weight(1f), icon = { Icon(Icons.Filled.Share, null, tint = Ink, modifier = Modifier.size(18.dp)) }) {
                context.startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_TEXT, address), null))
            }
        }
        Box(Modifier.padding(top = 16.dp).fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(WarnBack).padding(12.dp)) {
            Text("Send only GEM to this address. Other coins sent here are lost.", color = WarnInk, style = small)
        }
        if (vault) Text("For GEM that you keep for a long time. Taking them out needs two kinds of quantum-resistant signatures, so they stay safe if one kind is ever broken. Your recovery words open it too. For mining and contracts use the everyday address.", color = Mute, style = small, modifier = Modifier.padding(top = 12.dp))
        Spacer(Modifier.height(16.dp))
    }
}

@Composable
private fun Qr(text: String, modifier: Modifier) {
    val m = remember(text) { QrCode.encode(text) }
    Box(modifier, contentAlignment = Alignment.Center) {
        Canvas(Modifier.fillMaxSize()) {
            val cell = size.width / (QrCode.SIZE + 2)
            for (y in 0 until QrCode.SIZE) for (x in 0 until QrCode.SIZE) if (m[y][x]) drawRect(Ink, Offset((x + 1) * cell, (y + 1) * cell), Size(cell + 0.5f, cell + 0.5f))
        }
        // Level H (or Q for long addresses) keeps the code readable with the logo over its middle.
        Box(Modifier.size(46.dp).clip(RoundedCornerShape(8.dp)).background(Card), contentAlignment = Alignment.Center) {
            Image(painterResource(R.drawable.gem_logo), null, Modifier.size(40.dp))
        }
    }
}

@Composable
private fun CopyIcon() = Canvas(Modifier.size(18.dp)) {
    val s = size.width
    drawRoundRect(Ink, Offset(s * 0.32f, s * 0.32f), Size(s * 0.6f, s * 0.6f), CornerRadius(s * 0.1f), style = Stroke(s * 0.1f))
    drawRoundRect(Ink, Offset(s * 0.08f, s * 0.08f), Size(s * 0.6f, s * 0.6f), CornerRadius(s * 0.1f), style = Stroke(s * 0.1f))
}

@Composable
private fun ActivityScreen(vault: Vault) {
    val ui by WalletModel.ui.collectAsStateWithLifecycle()
    val time = remember { SimpleDateFormat("d MMM, HH:mm", Locale.US) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Activity")
        ui.problem?.let { Note(it, top = 0.dp) }
        if (ui.activity.isEmpty()) Text(if (ui.loading) "Loading…" else "No payments yet. Use Receive to get GEM.", color = Mute, style = small, modifier = Modifier.padding(vertical = 12.dp))
        ui.activity.forEach { a ->
            Row(Modifier.fillMaxWidth().padding(vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                Image(painterResource(R.drawable.gem_logo), null, Modifier.size(34.dp))
                Column(Modifier.weight(1f).padding(start = 12.dp)) {
                    Text(when (a.kind) { Kind.Mined -> "Mining reward"; Kind.Received -> "Received"; Kind.Sent -> "Sent" }, fontWeight = FontWeight.Medium, style = small)
                    val place = when (a.kind) { Kind.Mined -> "Block ${"%,d".format(a.height)}"; Kind.Sent -> if (a.address == ui.vault) "To your vault" else "To ${brief(a.address)}"; Kind.Received -> "At ${brief(a.address)}" }
                    Text(vault.note(a.tx).ifEmpty { place }, color = Mute, style = small, maxLines = 1)
                }
                Column(horizontalAlignment = Alignment.End) {
                    Text("${if (a.kind == Kind.Sent) "−" else "+"} ${Amount.short(a.value)} GEM", color = if (a.kind == Kind.Sent) Ink else Brand, fontWeight = FontWeight.Medium, style = small)
                    Text((if (a.time > 0) time.format(Date(a.time * 1000)) + " · " else "") + WalletModel.state(a), color = Mute, fontSize = 12.sp)
                }
            }
            HorizontalDivider(color = Line)
        }
        Spacer(Modifier.height(16.dp))
    }
}

private fun brief(a: String) = if (a.length > 16) a.take(10) + "…" + a.takeLast(4) else a

/** A thin track and a round thumb, as the slider of Bitgem Wallet on the PC. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun GemSlider(value: Float, onChange: (Float) -> Unit, range: ClosedFloatingPointRange<Float>, steps: Int) {
    Slider(value, onChange, valueRange = range, steps = steps,
        thumb = { Box(Modifier.size(22.dp).clip(RoundedCornerShape(11.dp)).background(Card).border(1.dp, Mute, RoundedCornerShape(11.dp)), contentAlignment = Alignment.Center) { Box(Modifier.size(12.dp).clip(RoundedCornerShape(6.dp)).background(Brand)) } },
        track = { state ->
            Canvas(Modifier.fillMaxWidth().height(4.dp)) {
                val f = (state.value - range.start) / (range.endInclusive - range.start)
                drawRoundRect(Line, cornerRadius = CornerRadius(2.dp.toPx()))
                drawRoundRect(Brand, size = Size(size.width * f, size.height), cornerRadius = CornerRadius(2.dp.toPx()))
            }
        })
}

@Composable
private fun SettingsScreen(vault: Vault, wallets: () -> Unit, forget: () -> Unit) {
    var times by remember { mutableFloatStateOf(vault.finalTimes.toFloat()) }
    var server by remember { mutableStateOf(vault.server) }
    var name by remember { mutableStateOf(vault.name) }
    var words by remember { mutableStateOf<List<String>?>(null) }
    var asking by remember { mutableStateOf(false) }
    val unlock = rememberUnlock()
    words?.let { w ->
        BackHandler { words = null }
        ShowWords(w, "Recovery words", "Make sure that nobody can see your screen.", "Done", back = { words = null }) { words = null }
        return
    }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Settings")
        Row(Modifier.fillMaxWidth().padding(vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f).padding(end = 12.dp)) { Text("Wallets", fontWeight = FontWeight.Medium, style = small); Text("Change the wallet or add another one", color = Mute, style = small) }
            Secondary("Wallets", Modifier.width(132.dp), onClick = wallets)
        }
        HorizontalDivider(color = Line)
        MinerRow()
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            val t = times.roundToInt()
            Text("Received GEM is final after", fontWeight = FontWeight.Medium, style = small)
            Text("Somebody with most of the mining could take a payment back while it is new. A payment waits until taking it back would cost this many times its value, so larger payments wait longer. You can spend coins after one block either way.", color = Mute, style = small)
            Text("${t}× its value · ${Finality.time(Finality.least(t))} to ${Finality.time(Finality.most(t))}", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(top = 10.dp))
            GemSlider(times, { times = it; vault.finalTimes = it.roundToInt() }, 1f..100f, 98)
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Text("Wallet name", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(bottom = 8.dp))
            Field(name, { name = it; if (it.isNotBlank()) vault.name = it.trim() }, mono = false)
        }
        HorizontalDivider(color = Line)
        Row(Modifier.fillMaxWidth().padding(vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f).padding(end = 12.dp)) { Text("Recovery words", fontWeight = FontWeight.Medium, style = small); Text("Show the words of this wallet again", color = Mute, style = small) }
            Secondary("Show words", Modifier.width(132.dp)) { unlock("Show recovery words") { val e = vault.entropy(); words = RecoveryWords.fromEntropy(e); e.wipe() } }
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Text("Bitgem server", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(bottom = 8.dp))
            Field(server, { server = it.trim() })
            Text("A phone runs no node. It asks this server for the coins of its addresses; the keys stay on the phone.", color = Mute, style = small, modifier = Modifier.padding(top = 6.dp))
            val good = Regex("^https?://[A-Za-z0-9.\\-\\[\\]:]+(:\\d+)?/?$").matches(server)
            if (server != vault.server) Row(Modifier.padding(top = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                Text(if (good) "" else "Write it as https://host or http://host:port", color = Bad, style = small, modifier = Modifier.weight(1f))
                Secondary("Use this server", Modifier.width(170.dp)) { if (good) { vault.server = server.trimEnd('/'); server = vault.server; WalletModel.refreshSoon() } }
            }
        }
        HorizontalDivider(color = Line)
        Row(Modifier.fillMaxWidth().padding(vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f).padding(end = 12.dp)) { Text("Remove from this phone", fontWeight = FontWeight.Medium, style = small); Text("Only the recovery words can bring it back", color = Mute, style = small) }
            Secondary("Remove", Modifier.width(132.dp)) { asking = true }
        }
        Spacer(Modifier.height(16.dp))
    }
    if (asking) AlertDialog(onDismissRequest = { asking = false },
        title = { Text("Remove ${vault.name}?") },
        text = { Text("Its coins stay on the network, but only its recovery words can open it again. Make sure you have them.") },
        confirmButton = { TextButton({ asking = false; unlock("Remove this wallet") { forget() } }) { Text("Remove", color = Bad) } },
        dismissButton = { TextButton({ asking = false }) { Text("Keep", color = Brand) } })
}

// ---------------------------------------------------------------- small parts

@Composable
internal fun Header(title: String, back: (() -> Unit)? = null) {
    Row(Modifier.fillMaxWidth().height(52.dp), verticalAlignment = Alignment.CenterVertically) {
        if (back != null) Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back", tint = Ink, modifier = Modifier.clip(RoundedCornerShape(20.dp)).clickable(onClick = back).padding(6.dp).size(24.dp))
        Text(title, fontSize = 18.sp, fontWeight = FontWeight.Medium, modifier = Modifier.padding(start = if (back != null) 8.dp else 0.dp))
    }
}

@Composable
private fun Label(text: String, top: Dp = 14.dp) = Text(text, fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(top = top, bottom = 6.dp))

@Composable
internal fun Kv(k: String, v: String, bold: Boolean = false) = Row(Modifier.fillMaxWidth().padding(vertical = 3.dp)) {
    Text(k, color = Mute, style = small, modifier = Modifier.weight(1f))
    Text(v, style = small, fontWeight = if (bold) FontWeight.Medium else FontWeight.Normal)
}

@Composable
private fun Note(text: String, top: Dp) = Box(Modifier.padding(top = top).fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(WarnBack).padding(12.dp)) {
    Text(text, color = WarnInk, style = small)
}

@Composable
private fun Field(value: String, onChange: (String) -> Unit, mono: Boolean = true, placeholder: String = "") {
    Box(Modifier.fillMaxWidth().border(BorderStroke(1.dp, Line), RoundedCornerShape(8.dp)).background(Card, RoundedCornerShape(8.dp)).padding(horizontal = 12.dp, vertical = 12.dp)) {
        if (value.isEmpty() && placeholder.isNotEmpty()) Text(placeholder, color = Mute, fontSize = 14.sp, fontFamily = FontFamily.Monospace)
        BasicTextField(value, onChange, singleLine = true, keyboardOptions = KeyboardOptions(autoCorrectEnabled = false),
            textStyle = TextStyle(fontSize = 14.sp, fontFamily = if (mono) FontFamily.Monospace else FontFamily.Default, color = Ink), modifier = Modifier.fillMaxWidth())
    }
}

@Composable
internal fun Primary(text: String, enabled: Boolean = true, onClick: () -> Unit) =
    Box(Modifier.fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(if (enabled) Brand else Brand.copy(alpha = 0.4f)).clickable(enabled = enabled, onClick = onClick).padding(vertical = 14.dp), contentAlignment = Alignment.Center) {
        Text(text, color = Color.White, fontWeight = FontWeight.Medium, fontSize = 16.sp)
    }

@Composable
internal fun Secondary(text: String, modifier: Modifier = Modifier.fillMaxWidth(), icon: (@Composable () -> Unit)? = null, onClick: () -> Unit) =
    Row(modifier.clip(RoundedCornerShape(10.dp)).background(Card).border(1.dp, Line, RoundedCornerShape(10.dp)).clickable(onClick = onClick).padding(vertical = 12.dp),
        horizontalArrangement = Arrangement.Center, verticalAlignment = Alignment.CenterVertically) {
        if (icon != null) { icon(); Spacer(Modifier.width(8.dp)) }
        Text(text, fontWeight = FontWeight.Medium, fontSize = 15.sp)
    }
