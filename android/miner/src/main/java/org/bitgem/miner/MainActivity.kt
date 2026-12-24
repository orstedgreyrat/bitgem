// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import android.Manifest
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlin.math.roundToInt

// The colours of Bitgem Miner on the PC (light).
private val Win = Color(0xFFFAF8F4)
private val Card = Color.White
private val Ink = Color(0xFF211A0E)
private val Mute = Color(0xFF655C4C)
private val Line = Color(0xFFE2DACB)
private val Brand = Color(0xFF8A5408)
private val Gold = Color(0xFFA8690F)
private val OnGoldSoft = Color(0xFFF1D9AD)
private val StartInk = Color(0xFF4A2E05)

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= 33) requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        val prefs = Prefs(this)
        if (prefs.wanted && MinerState.ui.value.phase == Phase.Off) MiningService.start(this)
        setContent {
            MaterialTheme(colorScheme = lightColorScheme(primary = Brand, background = Win, surface = Card, onSurface = Ink)) {
                var settings by remember { mutableStateOf(prefs.address.isEmpty()) }
                Surface(Modifier.fillMaxSize(), color = Win, contentColor = Ink) {
                    Box(Modifier.safeDrawingPadding()) {
                        if (settings) SettingsScreen(prefs) { settings = false } else MainScreen(prefs) { settings = true }
                    }
                }
            }
        }
    }
}

private val small = TextStyle(fontSize = 14.sp, lineHeight = 20.sp)
private fun gem(ors: Double) = "%,.2f GEM".format(ors / 1e8)

@Composable
private fun Header(title: String, back: (() -> Unit)? = null, action: String? = null, onAction: () -> Unit = {}) {
    Row(Modifier.fillMaxWidth().height(48.dp), verticalAlignment = Alignment.CenterVertically) {
        if (back != null) Text("←", fontSize = 22.sp, modifier = Modifier.clickable(onClick = back).padding(end = 12.dp))
        else Image(painterResource(R.drawable.miner_logo), null, Modifier.size(30.dp).clip(RoundedCornerShape(7.dp)))
        Text(title, fontSize = 18.sp, fontWeight = FontWeight.Medium, modifier = Modifier.padding(start = if (back == null) 10.dp else 0.dp).weight(1f))
        if (action != null) Text(action, color = Brand, fontWeight = FontWeight.Medium, fontSize = 15.sp, modifier = Modifier.clickable(onClick = onAction).padding(8.dp))
    }
}

@Composable
private fun Segment(options: List<String>, chosen: Int, enabled: List<Boolean> = options.map { true }, onPick: (Int) -> Unit) {
    Row(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(10.dp)).background(Card, RoundedCornerShape(10.dp)).padding(3.dp)) {
        options.forEachIndexed { i, o ->
            val on = i == chosen
            Box(Modifier.weight(1f).clip(RoundedCornerShape(8.dp)).background(if (on) Brand else Color.Transparent).clickable { onPick(i) }.padding(vertical = 9.dp), contentAlignment = Alignment.Center) {
                Text(o, color = if (on) Color.White else if (enabled[i]) Mute else Mute.copy(alpha = 0.5f), style = small)
            }
        }
    }
}

@Composable
private fun MainScreen(prefs: Prefs, openSettings: () -> Unit) {
    val ui by MinerState.ui.collectAsStateWithLifecycle()
    val context = LocalContext.current
    var aloneNote by remember { mutableStateOf(false) }
    val on = ui.phase != Phase.Off
    val mining = ui.phase == Phase.Mining
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        Header("Bitgem Miner", action = "Settings", onAction = openSettings)
        Spacer(Modifier.height(8.dp))
        Segment(listOf("Mine alone", "Mine together"), 1, listOf(false, true)) { aloneNote = it == 0 }
        if (aloneNote) Text("Mining alone needs a Bitgem node. On a phone, use Mine together; Bitgem Miner on a PC can mine alone.", color = Mute, style = small, modifier = Modifier.padding(top = 6.dp))
        Spacer(Modifier.height(12.dp))
        val warm = mining || ui.phase == Phase.Preparing
        Column(Modifier.fillMaxWidth().height(170.dp).clip(RoundedCornerShape(14.dp)).background(if (warm) Gold else Line).padding(16.dp)) {
            val fg = if (warm) Color.White else Ink
            Row(verticalAlignment = Alignment.CenterVertically) {
                if (mining) Box(Modifier.size(8.dp).clip(RoundedCornerShape(4.dp)).background(Color.White))
                Text(if (on) ui.why else "Not mining", color = fg, style = small, modifier = Modifier.padding(start = if (mining) 7.dp else 0.dp))
            }
            Row(verticalAlignment = Alignment.Bottom) {
                Text("%,.0f".format(ui.speed), color = if (warm) Color.White else Mute, fontSize = 36.sp, fontWeight = FontWeight.Medium)
                Text(" H/s", color = if (warm) Color.White else Mute, fontSize = 17.sp, modifier = Modifier.padding(bottom = 6.dp))
            }
            val sub = when (ui.phase) {
                Phase.Hot -> "Goes on by itself at ${prefs.pauseAbove - Prefs.RESUME_BELOW} °C"
                Phase.Mining -> ui.work?.let { "Block ${"%,d".format(it.height)} · share ${"%,d".format(it.share)}" } ?: ""
                else -> ""
            }
            Text(sub, color = if (warm) OnGoldSoft else Mute, style = small, fontFamily = FontFamily.Monospace)
            Spacer(Modifier.weight(1f))
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.Bottom) {
                Box(Modifier.width(92.dp).clip(RoundedCornerShape(8.dp)).background(Color.White).clickable { if (on) MiningService.stop(context) else MiningService.start(context) }.padding(vertical = 9.dp), contentAlignment = Alignment.Center) {
                    Text(if (on) "Stop" else "Start", color = StartInk, fontWeight = FontWeight.Medium, fontSize = 15.sp)
                }
                Spacer(Modifier.weight(1f))
                Column(horizontalAlignment = Alignment.End) {
                    Text("Today", color = fg, style = small)
                    Text("${ui.today} share${if (ui.today == 1) "" else "s"}", color = fg, fontSize = 17.sp, fontWeight = FontWeight.Medium)
                }
            }
        }
        Spacer(Modifier.height(12.dp))
        val w = ui.work
        Row(Modifier.fillMaxWidth().height(IntrinsicSize.Min).border(1.dp, Line, RoundedCornerShape(12.dp)).background(Card, RoundedCornerShape(12.dp))) {
            Stat("Per day", if (w == null) "–" else "~" + gem(w.part * w.reward * w.day), Modifier.weight(1f))
            Box(Modifier.width(1.dp).fillMaxHeight().background(Line))
            Stat("Block", if (w == null) "–" else gem(w.reward.toDouble()), Modifier.weight(1f))
            Box(Modifier.width(1.dp).fillMaxHeight().background(Line))
            Stat("Your part", if (w == null) "–" else "%.2f%%".format(w.part * 100), Modifier.weight(1f))
        }
        Text("Shares you found", fontWeight = FontWeight.Medium, fontSize = 16.sp, modifier = Modifier.padding(top = 18.dp, bottom = 4.dp))
        if (ui.events.isEmpty()) Text("None yet. A share counts for 6 hours of pool blocks.", color = Mute, style = small, modifier = Modifier.padding(vertical = 8.dp))
        ui.events.take(10).forEach { e ->
            Row(Modifier.fillMaxWidth().padding(vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) { Text(e.title, fontWeight = FontWeight.Medium, style = small); Text(e.detail, color = Mute, style = small) }
                if (e.amount.isNotEmpty()) Text(e.amount, color = Brand, fontWeight = FontWeight.Medium, style = small)
            }
            HorizontalDivider(color = Line)
        }
        Text("Mining log", fontWeight = FontWeight.Medium, fontSize = 16.sp, modifier = Modifier.padding(top = 18.dp, bottom = 6.dp))
        Column(Modifier.fillMaxWidth().border(1.dp, Line, RoundedCornerShape(12.dp)).background(Card, RoundedCornerShape(12.dp)).padding(10.dp)) {
            if (ui.log.isEmpty()) Text("Nothing yet", color = Mute, style = small)
            ui.log.take(40).forEach { l ->
                Row(Modifier.padding(vertical = 2.dp)) {
                    Text(l.at, color = Mute, fontFamily = FontFamily.Monospace, fontSize = 12.sp, modifier = Modifier.width(46.dp))
                    Text(l.text, color = if (l.good) Brand else Ink, fontFamily = FontFamily.Monospace, fontSize = 12.sp)
                }
            }
        }
        Spacer(Modifier.height(16.dp))
    }
}

@Composable
private fun Stat(label: String, value: String, modifier: Modifier) = Column(modifier.padding(vertical = 10.dp, horizontal = 4.dp), horizontalAlignment = Alignment.CenterHorizontally) {
    Text(label, color = Mute, style = small)
    Text(value, fontWeight = FontWeight.Medium, style = small, maxLines = 1)
}

@Composable
private fun Toggle(title: String, detail: String, value: Boolean, onChange: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().padding(vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) { Text(title, fontWeight = FontWeight.Medium, style = small); Text(detail, color = Mute, style = small) }
        Switch(value, onChange, colors = SwitchDefaults.colors(checkedTrackColor = Brand))
    }
    HorizontalDivider(color = Line)
}

@Composable
private fun Field(value: String, onChange: (String) -> Unit, mono: Boolean = true) {
    BasicTextField(value, onChange, singleLine = true, textStyle = TextStyle(fontSize = 14.sp, fontFamily = if (mono) FontFamily.Monospace else FontFamily.Default, color = Ink),
        modifier = Modifier.fillMaxWidth().border(BorderStroke(1.dp, Line), RoundedCornerShape(8.dp)).background(Card, RoundedCornerShape(8.dp)).padding(horizontal = 10.dp, vertical = 11.dp))
}

private val sliderColors @Composable get() = SliderDefaults.colors(thumbColor = Brand, activeTrackColor = Brand, inactiveTrackColor = Line, activeTickColor = Color.Transparent, inactiveTickColor = Color.Transparent)

@Composable
private fun SettingsScreen(prefs: Prefs, back: () -> Unit) {
    var charging by remember { mutableStateOf(prefs.chargingOnly) }
    var screenOff by remember { mutableStateOf(prefs.screenOffOnly) }
    var threads by remember { mutableFloatStateOf(prefs.threads.toFloat()) }
    var pause by remember { mutableFloatStateOf(prefs.pauseAbove.toFloat()) }
    var light by remember { mutableStateOf(prefs.light) }
    var address by remember { mutableStateOf(prefs.address) }
    var helper by remember { mutableStateOf(prefs.helper) }
    val good = GemAddress.valid(address)
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp)) {
        // Without an address there is nothing to mine for, so the main screen waits until one is set.
        BackHandler(good) { back() }
        Header("Settings", back = if (good) back else null)
        Toggle("Only while charging", "Keeps your battery healthy", charging) { charging = it; prefs.chargingOnly = it }
        Toggle("Only with screen off", "The phone stays smooth", screenOff) { screenOff = it; prefs.screenOffOnly = it }
        Column(Modifier.padding(vertical = 10.dp)) {
            Row { Text("Threads", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.weight(1f)); Text("${threads.roundToInt()} of ${prefs.cores}", fontWeight = FontWeight.Medium, style = small) }
            Slider(threads, { threads = it; prefs.threads = it.roundToInt() }, valueRange = 1f..prefs.cores.toFloat(), steps = maxOf(0, prefs.cores - 2), colors = sliderColors)
            Text("The rest stay free for the phone", color = Mute, style = small)
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Row { Text("Pause above", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.weight(1f)); Text("${pause.roundToInt()} °C", fontWeight = FontWeight.Medium, style = small) }
            Slider(pause, { pause = it; prefs.pauseAbove = it.roundToInt() }, valueRange = 35f..50f, steps = 14, colors = sliderColors)
            Text("Starts again below ${pause.roundToInt() - Prefs.RESUME_BELOW} °C", color = Mute, style = small)
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Text("Memory", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(bottom = 8.dp))
            Segment(listOf("Fast · 2.3 GB", "Light · 256 MB"), if (light) 1 else 0) { light = it == 1; prefs.light = light }
            Text("Light is 10 times slower, for 4 GB phones", color = Mute, style = small, modifier = Modifier.padding(top = 6.dp))
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Text("Pay to this GEM address", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(bottom = 8.dp))
            Field(address, { address = it.trim(); if (GemAddress.valid(address)) prefs.address = address.lowercase() })
            Text(if (address.isEmpty()) "Copy it from Receive in Bitgem Wallet" else if (good) (if (Prefs.LAUNCHED) "A GEM address" else "A GEM address of the test network") else "Not a GEM address of ${if (Prefs.LAUNCHED) "the Bitgem network" else "the test network"} (${Prefs.NET}1z…)", color = if (address.isEmpty() || good) Mute else Color(0xFFA3262F), style = small, modifier = Modifier.padding(top = 6.dp))
        }
        HorizontalDivider(color = Line)
        Column(Modifier.padding(vertical = 10.dp)) {
            Text("Pool member to try first", fontWeight = FontWeight.Medium, style = small, modifier = Modifier.padding(bottom = 8.dp))
            Field(helper, { helper = it.trim(); if (helper.isEmpty() || Members.valid(helper)) prefs.helper = helper })
            Text("Optional, as host:port. Any member of Mine together with a Bitgem node can make the work for this phone; the phone finds them by itself and moves on when one stops.", color = Mute, style = small, modifier = Modifier.padding(top = 6.dp))
        }
        Spacer(Modifier.height(16.dp))
    }
}
