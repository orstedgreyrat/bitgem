// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

package org.bitgem.miner

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

enum class Phase { Off, Waiting, Preparing, Mining, Charger, Screen, Hot }

data class LogLine(val at: String, val text: String, val good: Boolean)
data class Event(val title: String, val detail: String, val amount: String = "")

data class Ui(
    val phase: Phase = Phase.Off,
    val why: String = "",
    val speed: Double = 0.0,
    val percent: Int = 0,
    val sample: String = "",
    val temp: Double = 0.0,
    val charging: Boolean = false,
    val today: Int = 0,
    val work: Work? = null,
    val events: List<Event> = emptyList(),
    val log: List<LogLine> = emptyList(),
)

/** What the mining service shows to the window and the notification. */
object MinerState {
    val ui = MutableStateFlow(Ui())
    private val clock = SimpleDateFormat("HH:mm", Locale.US)

    fun log(text: String, good: Boolean = false) = ui.update { it.copy(log = (listOf(LogLine(clock.format(Date()), text, good)) + it.log).take(200)) }
    fun event(e: Event) = ui.update { it.copy(events = (listOf(e) + it.events).take(30)) }
}
