// Bitgem Explorer pages. Plain JavaScript, no libraries: everything comes from this computer's explorer.
"use strict";

const COIN = 100000000;
const $ = (s, el = document) => el.querySelector(s);
const view = $("#view");
let timer = null, summary = null, route = "";

const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const num = n => Math.round(n).toLocaleString("en-US");
function gem(ors, digits) {
  const v = ors / COIN;
  if (digits !== undefined) return v.toLocaleString("en-US", { minimumFractionDigits: digits, maximumFractionDigits: digits });
  // Up to 8 decimals, without zeros at the end, at least 2.
  let s = v.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 8 });
  return s;
}
function short(ors) {
  const v = ors / COIN;
  if (v === 0) return "0";
  if (v < 0.001) return v.toPrecision(2).replace(/0+$/, "").replace(/\.$/, "");
  return v.toLocaleString("en-US", { maximumFractionDigits: v < 1 ? 3 : 2 });
}
function rate(r) {
  if (r === 0) return "0";
  if (r >= 10) return num(r);
  if (r >= 1) return (Math.round(r * 10) / 10).toString();
  return r.toFixed(2);
}
const bytes = b => b >= 1e6 ? (b / 1e6).toFixed(2) + " MB" : b >= 1e3 ? (b / 1e3).toFixed(1) + " kB" : b + " B";
const now = () => Date.now() / 1000;
function ago(t) {
  const s = Math.max(0, now() - t);
  if (s < 60) return "Just now";
  if (s < 3600) { const m = Math.round(s / 60); return `${m} minute${m === 1 ? "" : "s"} ago`; }
  if (s < 86400) { const h = Math.round(s / 3600); return `${h} hour${h === 1 ? "" : "s"} ago`; }
  const d = Math.round(s / 86400); return `${d} day${d === 1 ? "" : "s"} ago`;
}
const agoShort = t => ago(t).replace(" minutes", " min").replace(" minute", " min").replace(" hours", " h").replace(" hour", " h");
// Every date and time of the explorer is in one time zone, Tokyo unless the reader picks another below, and written 26/12/29 01:06.
const ZONES = ["Asia/Tokyo", "UTC", "Asia/Seoul", "Asia/Shanghai", "Asia/Singapore", "Asia/Jakarta", "Asia/Kolkata", "Asia/Dubai", "Europe/Moscow", "Europe/Istanbul", "Europe/Berlin", "Europe/London", "America/Sao_Paulo", "America/New_York", "America/Chicago", "America/Los_Angeles", "Australia/Sydney"];
const OWN = Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
let zone = ZONES[0], zoneClock, zoneHours;
function setZone(id) {
  try { zoneClock = new Intl.DateTimeFormat("en-US", { timeZone: id, hourCycle: "h23", year: "numeric", month: "numeric", day: "numeric", hour: "numeric", minute: "numeric" }); zone = id; }
  catch { zoneClock = null; zone = "UTC"; }
  zoneHours = new Map();
}
/** The seconds the zone is ahead of UTC at a time: summer time makes it differ over the year. */
function ahead(t) {
  const hour = Math.floor(t / 900);
  if (!zoneHours.has(hour)) {
    const p = zoneClock ? Object.fromEntries(zoneClock.formatToParts(new Date(hour * 900000)).map(x => [x.type, +x.value])) : null;
    zoneHours.set(hour, p ? Date.UTC(p.year, p.month - 1, p.day, p.hour, p.minute) / 1000 - hour * 900 : 0);
  }
  return zoneHours.get(hour);
}
const placeOf = id => id.split("/").pop().replaceAll("_", " "), place = () => placeOf(zone);
let saved = null;
try { saved = localStorage.getItem("zone"); } catch { }
setZone(saved || ZONES[0]);
const local = t => new Date((t + ahead(t)) * 1000).toISOString();
const ymd = t => local(t).slice(2, 10).replaceAll("-", "/");
const hm = t => local(t).slice(11, 16);
// Far ahead only the month is known; the year is whole there, so that nobody takes it for a day.
const ym = t => local(t).slice(0, 7).replace("-", "/");
const when = t => `${ymd(t)} ${local(t).slice(11, 19)} ${place()}`;
const cut = (s, a = 8, b = 6) => s && s.length > a + b + 1 ? s.slice(0, a) + "…" + s.slice(-b) : s;
const ratePill = r => `${rate(r)}<span class="unit">ors/vB</span>`;

// The copy on bitgem.org names the server that answers; the explorer's own pages ask the server they came from.
const SERVER = document.querySelector("meta[name=api]")?.content ?? "";
async function api(path) {
  const r = await fetch(SERVER + "/api/" + path, { cache: "no-store" });
  const body = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(body.error || "The explorer did not answer");
  return body;
}

function notice(text, bad) {
  const n = $("#notice");
  n.hidden = !text;
  n.textContent = text || "";
  n.classList.toggle("err", !!bad);
}

// Who found a pool block: the validator whose pool it is, or everybody who mines together.
const poolName = (b, open = "Mined together") => b.validator ? esc(b.validator.name) : open;
const poolTip = b => `${b.validator ? `Pool of the validator ${esc(b.validator.name)}` : "Mined together"}, ${b.members} member${b.members === 1 ? "" : "s"}`;

// Colours of the waiting blocks: the higher the fee, the warmer, as mempool.space does it.
// Bitgem wallets pay 10 ors/vB while blocks have room, so that is still green.
const FEE_STEPS = [1, 3, 6, 10, 15, 20, 30, 40, 60, 80, 100, 150, 200, 300, 500, 1000];
const FEE_COLOURS = ["#4f6b00", "#557d00", "#637d02", "#6d7d04", "#7d7d06", "#8c7d09", "#9b7d0c", "#aa7d0f", "#bb7d11", "#bf7319", "#be6820", "#bd5c28", "#bc4f30", "#bb4339", "#bb373f", "#b9254b", "#b00259"];
function feeColour(r) { let i = 0; while (i < FEE_STEPS.length && r >= FEE_STEPS[i]) i++; return FEE_COLOURS[Math.min(i, FEE_COLOURS.length - 1)]; }

/* ---------- Routing ---------- */

function go(hash) { if (location.hash === hash) render(); else location.hash = hash; }
window.addEventListener("hashchange", render);
/** The time zones to pick from, below on every page. */
function paintZones() {
  const written = id => { const now = zone; setZone(id); const m = Math.round(ahead(Date.now() / 1000) / 60), text = m ? `UTC${m < 0 ? "-" : "+"}${Math.floor(Math.abs(m) / 60)}${m % 60 ? ":" + String(Math.abs(m) % 60).padStart(2, "0") : ""}` : "UTC"; setZone(now); return text; };
  const option = (id, name) => `<option value="${esc(id)}"${id === zone ? " selected" : ""}>${esc(name)}${id === "UTC" ? "" : ` (${written(id)})`}</option>`;
  const more = [OWN, zone].filter((id, i, all) => !ZONES.includes(id) && all.indexOf(id) === i);
  $("#zone").innerHTML = [...ZONES, ...more].map(id => option(id, placeOf(id) + (id === OWN && id !== "UTC" ? ", your computer" : ""))).join("");
  $("#zone").onchange = e => { setZone(e.target.value); try { localStorage.setItem("zone", zone); } catch { } const y = scrollY; render(); scrollTo(0, y); };
}
paintZones();
document.addEventListener("DOMContentLoaded", () => {
  $("#search").addEventListener("submit", async e => {
    e.preventDefault();
    const q = $("#q").value.trim();
    if (!q) return;
    try {
      const f = await api("search?q=" + encodeURIComponent(q));
      $("#q").value = "";
      go(`#/${f.kind}/${encodeURIComponent(f.id)}`);
    } catch (x) { notice(x.message, true); setTimeout(() => notice(summary?.problem), 4000); }
  });
  render();
});

function render() {
  clearInterval(timer);
  timer = null;
  hideTip();
  const parts = (location.hash.replace(/^#\/?/, "") || "").split("/").map(decodeURIComponent);
  route = parts[0] || "home";
  document.querySelectorAll("nav a").forEach(a => a.classList.toggle("on", a.dataset.nav === route || (route === "block" && a.dataset.nav === "blocks")));
  window.scrollTo(0, 0);
  const page = { home: home, blocks: () => blocks(parts[1]), validators: validators, rewards: rewards, holders: holders, block: () => block(parts[1], parts[2]), tx: () => tx(parts[1]), address: () => address(parts[1]), account: () => account(parts[1]) }[route];
  if (!page) return missing("This page does not exist");
  page().catch(x => missing(x.message));
}

function missing(text) {
  view.innerHTML = `<div class="missing"><h1>${esc(text)}</h1><p><a href="#/">Back to the dashboard</a></p></div>`;
}

async function loadSummary() {
  summary = await api("summary");
  const names = { practice: "Practice", test: "Testnet", main: "Mainnet" };
  $("#net").textContent = names[summary.network] || summary.network;
  notice(summary.problem || (summary.connected ? "" : "Waiting for the Bitgem node"));
  return summary;
}

/* ---------- Dashboard ---------- */

async function home() {
  await loadSummary();
  view.innerHTML = `
  <section class="chain"><div class="chain-in">
    <div class="mempool-blocks" id="upcoming"></div>
    <div class="divider-tip">⇅</div><div class="divider"></div>
    <div class="mined-blocks" id="mined"></div>
  </div></section>
  <div class="grid">
    <div><div class="label">Transaction fees</div><div class="card" id="fees"></div></div>
    <div><div class="label"><span id="pace-title"></span><span class="side" id="pace-tabs"><button data-tab="difficulty">difficulty</button> | <button data-tab="halving">halving</button></span></div><div class="card" id="pace"></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center">Next block <span class="dim small" id="next-info"></span></div>
      <div class="goggles" id="goggles"><canvas></canvas><div class="empty" hidden>The next block is empty: no payments are waiting</div></div></div></div>
    <div><div class="card" id="stats"></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center;margin-bottom:6px"><a href="#/blocks">Recent blocks</a></div><table class="list" id="recent-blocks"></table></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center;margin-bottom:6px">Recent transactions</div><table class="list" id="recent-txs"></table></div></div>
  </div>`;
  $("#pace-tabs").onclick = e => { const b = e.target.closest("button"); if (b) { paceTab = b.dataset.tab; paintPace(); } };
  paintHome();
  timer = setInterval(async () => {
    if (route !== "home") return;
    try { await loadSummary(); paintHome(); } catch (x) { notice("The explorer does not answer. Is bitgem-explorer still running?", true); }
  }, 3000);
}

// Dollars for a GEM. There is no market price yet.
const PRICE = 0;

function paintHome() {
  const s = summary;
  const sinceTip = s.tipTime ? Math.max(0, now() - s.tipTime) : 0;
  // Waiting blocks, the next one nearest to the line.
  $("#upcoming").innerHTML = s.upcoming.map((b, i) => {
    const minutes = Math.max(1, Math.round(((i + 1) * s.blockSeconds - sinceTip) / 60));
    return `<a class="block waiting" style="background:${feeColour(b.medianRate)}" href="#/" title="Projected from the mempool">
      <div class="rate">~${rate(b.medianRate)} ors/vB</div>
      <div class="range">${rate(b.minRate)} - ${rate(b.maxRate)} ors/vB</div>
      <div class="fees">${short(b.fees)} GEM</div>
      <div class="txs">${num(b.txs)} transaction${b.txs === 1 ? "" : "s"}</div>
      <div class="when">In ~${minutes} minute${minutes === 1 ? "" : "s"}</div></a>`;
  }).join("") || `<div class="block waiting" style="background:#3a3f5c;cursor:default"><div class="txs">Mempool is empty</div></div>`;
  $("#mined").innerHTML = s.blocks.map(b => `
    <a class="block mined" href="#/block/${b.height}">
      <div class="height">${num(b.height)}</div>
      <div class="rate">~${rate(b.txs > 1 ? b.medianRate : 0)} ors/vB</div>
      <div class="range">${b.txs > 1 ? `${rate(b.minRate)} - ${rate(b.maxRate)} ors/vB` : "No payments"}</div>
      <div class="fees">${short(b.fees)} GEM</div>
      <div class="txs">${num(b.txs)} transaction${b.txs === 1 ? "" : "s"}</div>
      <div class="when">${ago(b.time)}</div>
      ${b.pool ? `<div class="who" title="${poolTip(b)}">${poolName(b)} · ${b.members}</div>` : `<div class="who mono">${esc(cut(b.miner, 9, 4))}</div>`}
    </a>`).join("");

  const f = s.fees, typ = v => { const o = Math.ceil(v * s.typicalVSize); return o < 100000 ? `${num(o)} ors` : `${short(o)} GEM`; };
  $("#fees").innerHTML = `
    <div class="priority"><span>No Priority</span><i></i><div><span>Low Priority</span><span>Medium Priority</span><span>High Priority</span></div></div>
    <div class="fees4">${[f.none, f.low, f.medium, f.high].map((v, i) => `${i === 1 ? "<i></i>" : ""}<div><div class="v">${ratePill(v)}</div><div class="g" title="A usual payment of ${num(s.typicalVSize)} vB: ${typ(v)}. GEM has no market price yet.">$${(Math.ceil(v * s.typicalVSize) / COIN * PRICE).toFixed(2)}</div></div>`).join("")}</div>`;

  paintPace();

  const m = s.mempool, used = m.limit ? Math.min(100, m.usage / m.limit * 100) : 0;
  $("#stats").innerHTML = `
    <div class="three" style="margin-top:0">
      <div><div class="stat-title">Minimum fee</div><div class="v" style="margin-top:6px">${ratePill(m.minimum)}</div></div>
      <div><div class="stat-title">Memory Usage</div><div class="mem-bar"><i style="width:${used.toFixed(1)}%;background:${used > 80 ? "#dc3545" : used > 50 ? "#c98500" : "#1d9e75"}"></i><span>${megabytes(m.usage)} / ${megabytes(m.limit)}</span></div></div>
      <div><div class="stat-title">Unconfirmed</div><div class="v" style="margin-top:6px">${num(m.count)} <span class="unit">TXs</span></div></div>
    </div>
    <div class="stat-title" style="text-align:center;margin:20px 0 6px">Incoming Transactions</div>
    <canvas id="incoming" role="img" aria-label="Virtual bytes of new payments per second, up to two hours back"></canvas>`;
  drawIncoming($("#incoming"), s.history, (s.blockVSize || 1000000) / s.blockSeconds);

  const nextSize = s.next.reduce((a, t) => a + t.v, 0);
  $("#next-info").textContent = s.next.length ? `· ${num(s.next.length)} transactions · ${bytes(nextSize)}` : "";
  drawGoggles(s.next, s.blockVSize || 1000000);

  $("#recent-blocks").innerHTML = `<colgroup><col style="width:15%"><col style="width:24%"><col style="width:31%"><col style="width:11%"><col style="width:19%"></colgroup>
    <tr><th>Height</th><th>Mined</th><th>Miner</th><th class="r">TXs</th><th class="r">Size</th></tr>` +
    s.blocks.slice(0, 6).map(b => `<tr><td><a href="#/block/${b.height}">${num(b.height)}</a></td><td>${agoShort(b.time)}</td>
      <td>${b.pool ? `<span class="badge pool" title="${poolTip(b)}">${poolName(b, "Together")} · ${b.members}</span>` : `<a class="mono small" href="#/address/${esc(b.miner)}">${esc(cut(b.miner, 9, 4))}</a>`}</td>
      <td class="r">${num(b.txs)}</td><td class="r">${bytes(b.size)}</td></tr>`).join("");
  $("#recent-txs").innerHTML = `<colgroup><col style="width:44%"><col style="width:28%"><col style="width:28%"></colgroup>
    <tr><th>TXID</th><th class="r">Amount</th><th class="r">Fee</th></tr>` +
    (s.recent.length ? s.recent.map(t => `<tr><td><a class="mono" href="#/tx/${t.id}">${cut(t.id, 10, 5)}</a></td>
      <td class="r">${t.value === null ? "" : `${short(t.value)} <span class="unit">GEM</span>`}</td><td class="r">${ratePill(t.rate)}</td></tr>`).join("")
      : `<tr><td colspan="3" class="dim">No payments yet</td></tr>`);
}

let paceTab = "difficulty";
function paintPace() {
  const s = summary, halving = paceTab === "halving";
  $("#pace-title").textContent = halving ? "Halving, next block" : "Difficulty adjustment";
  document.querySelectorAll("#pace-tabs button").forEach(b => { const on = b.dataset.tab === paceTab; b.classList.toggle("on", on); b.setAttribute("aria-pressed", on); });
  const sinceTip = s.tipTime ? Math.max(0, now() - s.tipTime) : 0, p = s.pace, part = Math.min(100, sinceTip / s.blockSeconds * 100), change = p.change * 100;
  const wait = Math.ceil((s.blockSeconds - sinceTip) / 60);
  const soon = wait > 0 ? `In ~${wait} minute${wait === 1 ? "" : "s"}` : "Any moment";
  const bar = `<div class="bar" title="Time since the last block, against ${s.blockSeconds / 60} minutes"><i style="width:${part.toFixed(1)}%"></i>${part >= 100 ? "" : `<b style="left:calc(${part.toFixed(1)}% - 4px)"></b>`}</div>`;
  if (halving) {
    const last = s.height ? minerPart(planAt(s.height - 1).pay) : 0, next = minerPart(planAt(s.height).pay);
    // When it is expected; once that has passed, now.
    const at = Math.max(s.tipTime + s.blockSeconds, now());
    $("#pace").innerHTML = `
    ${bar}
    <div class="three">
      <div><div class="v">${gem(next, 6)} <span class="unit">GEM</span></div><div class="d">For the miner of block ${num(s.height + 1)}</div></div>
      <div><div class="v bad">▼ ${gem(Math.max(0, last - next), 6)}</div><div class="d">GEM less than block ${num(s.height)}</div></div>
      <div><div class="v">${ymd(at)} ${hm(at)}</div><div class="d">${place()} time. ${soon}</div></div>
    </div>
    <div class="dim small" style="text-align:center;margin-top:10px">Smooth halving: the reward falls a little with every block</div>`;
    return;
  }
  $("#pace").innerHTML = `
    ${bar}
    <div class="three">
      <div><div class="v">~${(p.seconds / 60).toFixed(1)} minutes</div><div class="d">Average block time</div></div>
      <div><div class="v ${change > 0.005 ? "good" : change < -0.005 ? "bad" : ""}">${change > 0.005 ? "▲" : change < -0.005 ? "▼" : ""} ${Math.abs(change).toFixed(2)} %</div><div class="d">Over the last ${p.blocks} blocks</div></div>
      <div><div class="v">${soon}</div><div class="d">Next adjustment</div></div>
    </div>
    <div class="dim small" style="text-align:center;margin-top:10px">The difficulty follows every block (LWMA) · ${fmtSpeed(s.speed)}</div>`;
}

function fmtSpeed(h) {
  const u = [["H/s", 1], ["kH/s", 1e3], ["MH/s", 1e6], ["GH/s", 1e9], ["TH/s", 1e12]];
  let i = 0; while (i < u.length - 1 && h >= u[i + 1][1]) i++;
  return `network ${(h / u[i][1]).toFixed(h / u[i][1] < 10 ? 2 : 1)} ${u[i][0]}`;
}

function sharp(canvas) {
  const r = window.devicePixelRatio || 1, w = canvas.clientWidth, h = canvas.clientHeight;
  if (canvas.width !== Math.round(w * r) || canvas.height !== Math.round(h * r)) { canvas.width = Math.round(w * r); canvas.height = Math.round(h * r); }
  const g = canvas.getContext("2d");
  g.setTransform(r, 0, 0, r, 0, 0);
  g.clearRect(0, 0, w, h);
  return { g, w, h };
}

const megabytes = b => b >= 1e6 ? Math.round(b / 1e6) + " MB" : bytes(b);

// Where the pointer is on the chart, kept while the page draws it again with new numbers.
let incomingAt = null;
/** New payments in virtual bytes per second. What the blocks have room for is the white line. */
function drawIncoming(canvas, history, room) {
  canvas.style.height = innerWidth < 600 ? "240px" : "320px";
  const { g, w, h } = sharp(canvas);
  const pts = history.map(p => ({ t: p.t, v: p.v ?? 0 }));
  const left = 48, right = 10, bottom = 30, top = 14, until = pts.length ? pts[pts.length - 1].t : Math.floor(now());
  const span = Math.min(7200, Math.max(1800, pts.length ? until - pts[0].t : 0)), from = until - span;
  // The scale follows the payments; without any it shows the room in the blocks.
  const peak = Math.max(0, ...pts.map(p => p.v)), want = peak ? Math.max(peak * 1.1, 10) : room * 1.2;
  const rough = want / 6, ten = 10 ** Math.floor(Math.log10(rough)), step = [1, 2, 5, 10].map(n => n * ten).find(n => n >= rough), max = Math.ceil(want / step) * step;
  const X = t => left + (w - left - right) * (t - from) / span, Y = v => top + (h - top - bottom) * (1 - v / max);
  g.font = "12.5px system-ui, sans-serif";
  g.lineWidth = 1;
  g.setLineDash([1, 2]);
  g.textAlign = "right";
  for (let v = 0; v <= max + step / 2; v += step) {
    const y = Math.round(Y(v)) + .5;
    if (v) { g.strokeStyle = "#4a4f6e"; g.beginPath(); g.moveTo(left, y); g.lineTo(w - right, y); g.stroke(); }
    g.fillStyle = "#6b7090"; g.fillText(num(v), left - 9, y + 4);
  }
  g.setLineDash([]);
  g.strokeStyle = "#6b7090";
  g.beginPath(); g.moveTo(left, Math.round(Y(0)) + .5); g.lineTo(w - right, Math.round(Y(0)) + .5); g.stroke();
  g.textAlign = "center";
  const every = [300, 600, 900, 1800, 3600].find(n => (w - left) / (span / n) >= 58) || 3600;
  // Whole quarters and hours of the clock in the time zone.
  const shift = ahead(until);
  for (let t = Math.ceil((from + shift) / every) * every - shift; t <= until; t += every) {
    const x = Math.round(X(t)) + .5;
    g.beginPath(); g.moveTo(x, Y(0)); g.lineTo(x, Y(0) + 5); g.stroke();
    const whole = (t + shift) % 3600 === 0;
    g.font = (whole ? "700 " : "") + "12.5px system-ui, sans-serif"; g.fillStyle = whole ? "#9aa0b8" : "#6b7090";
    if (x > left + 14 && x < w - 16) g.fillText(hm(t), x, h - 6);
  }
  if (pts.length > 1) {
    // Green while the blocks have room for it, then yellow, orange and red.
    const line = g.createLinearGradient(0, Y(room * 2.4), 0, Y(0)), at = m => 1 - m / 2.4;
    for (const [m, colour] of [[2.4, "#e91e63"], [2, "#e91e63"], [1.7, "#fb8c00"], [1.3, "#fdd835"], [1.02, "#fdd835"], [1, "#7cb342"], [0, "#7cb342"]]) line.addColorStop(at(m), colour);
    g.beginPath(); pts.forEach((p, i) => i ? g.lineTo(X(p.t), Y(p.v)) : g.moveTo(X(p.t), Y(p.v)));
    g.strokeStyle = line; g.lineWidth = 3; g.lineJoin = "round"; g.stroke();
  }
  if (room < max) { g.setLineDash([10, 5]); g.strokeStyle = "#fff"; g.lineWidth = 2; g.beginPath(); g.moveTo(left, Y(room)); g.lineTo(w - right, Y(room)); g.stroke(); g.setLineDash([]); }
  const picture = g.getImageData(0, 0, canvas.width, canvas.height);
  const point = () => {
    g.putImageData(picture, 0, 0);
    if (!incomingAt || !pts.length) return hideTip();
    const r = canvas.getBoundingClientRect(), t = from + (incomingAt.x - r.left - left) / (w - left - right) * span;
    if (t < from - span * .03 || t > until + span * .03) return hideTip();
    const p = pts.reduce((a, b) => Math.abs(b.t - t) < Math.abs(a.t - t) ? b : a), colour = p.v <= room ? "#7cb342" : p.v <= room * 1.5 ? "#fdd835" : p.v <= room * 2 ? "#fb8c00" : "#e91e63";
    g.setLineDash([4, 3]); g.strokeStyle = "#c8cbd9"; g.lineWidth = 1;
    g.beginPath(); g.moveTo(Math.round(X(p.t)) + .5, top); g.lineTo(Math.round(X(p.t)) + .5, Y(0)); g.stroke(); g.setLineDash([]);
    g.beginPath(); g.arc(X(p.t), Y(p.v), 5, 0, 7); g.fillStyle = colour; g.fill(); g.strokeStyle = "#1d1f31"; g.lineWidth = 2; g.stroke();
    showTip({ clientX: 0, clientY: 0 }, `<b>${hm(p.t)}</b> <span class="dim">${place()}</span><div class="tip-row"><i style="background:${colour}"></i><span>${num(p.v)} <span class="unit">vB/s</span></span></div>`);
    // Beside the line, on the side that has room, and inside the chart.
    const x = r.left + X(p.t), wide = tipEl.offsetWidth;
    tipEl.style.left = Math.max(4, x - wide - 14 > r.left ? x - wide - 14 : Math.min(innerWidth - wide - 4, x + 14)) + "px";
    tipEl.style.top = r.top + top + "px";
  };
  canvas.onpointerdown = canvas.onpointermove = e => { incomingAt = { x: e.clientX }; point(); };
  canvas.onpointerleave = canvas.onpointercancel = () => { incomingAt = null; point(); };
  if (incomingAt) point();
}

// The next block as squares, one per payment, sized by its bytes and coloured by its fee: like mempool.space's view of a block.
let gogglesBoxes = [];
function drawGoggles(txs, blockVSize) {
  const box = $("#goggles"), canvas = $("canvas", box);
  $(".empty", box).hidden = txs.length > 0;
  const { g, w } = sharp(canvas);
  const grid = 75, cell = w / grid, unit = blockVSize / (grid * grid);
  const used = new Uint8Array(grid * grid);
  let first = 0;
  gogglesBoxes = [];
  for (const t of txs) {
    const side = Math.max(1, Math.min(grid, Math.round(Math.sqrt(t.v / unit))));
    while (first < used.length && used[first]) first++;
    let placed = false;
    for (let at = first; at < used.length && !placed; at++) {
      if (used[at]) continue;
      const x = at % grid, y = Math.floor(at / grid);
      if (x + side > grid || y + side > grid) continue;
      let free = true;
      for (let dy = 0; dy < side && free; dy++) for (let dx = 0; dx < side; dx++) if (used[(y + dy) * grid + x + dx]) { free = false; break; }
      if (!free) continue;
      for (let dy = 0; dy < side; dy++) for (let dx = 0; dx < side; dx++) used[(y + dy) * grid + x + dx] = 1;
      g.fillStyle = feeColour(t.r);
      g.fillRect(x * cell + 0.5, y * cell + 0.5, side * cell - 1, side * cell - 1);
      gogglesBoxes.push({ x: x * cell, y: y * cell, s: side * cell, t });
      placed = true;
    }
  }
  canvas.onmousemove = e => {
    const r = canvas.getBoundingClientRect(), px = e.clientX - r.left, py = e.clientY - r.top;
    const hit = gogglesBoxes.find(b => px >= b.x && px < b.x + b.s && py >= b.y && py < b.y + b.s);
    canvas.style.cursor = hit ? "pointer" : "default";
    if (hit) showTip(e, `<span class="mono">${cut(hit.t.id, 10, 6)}</span><br>${rate(hit.t.r)} ors/vB · ${num(hit.t.v)} vB`); else hideTip();
  };
  canvas.onmouseleave = hideTip;
  canvas.onclick = e => {
    const r = canvas.getBoundingClientRect(), px = e.clientX - r.left, py = e.clientY - r.top;
    const hit = gogglesBoxes.find(b => px >= b.x && px < b.x + b.s && py >= b.y && py < b.y + b.s);
    if (hit) go("#/tx/" + hit.t.id);
  };
}

let tipEl = null;
function showTip(e, html) {
  if (!tipEl) { tipEl = document.createElement("div"); tipEl.className = "tip"; document.body.appendChild(tipEl); }
  tipEl.innerHTML = html;
  tipEl.style.left = Math.min(innerWidth - tipEl.offsetWidth - 8, e.clientX + 14) + "px";
  tipEl.style.top = e.clientY + 14 + "px";
  tipEl.hidden = false;
}
function hideTip() { if (tipEl) tipEl.hidden = true; }

/* ---------- Blocks list ---------- */

async function blocks(from) {
  if (!summary) await loadSummary();
  const list = await api("blocks" + (from ? "?from=" + encodeURIComponent(from) : ""));
  const top = list.length ? list[0].height : 0, tip = summary.height;
  view.innerHTML = `<div class="page-head"><h1>Blocks</h1></div>
  <div class="card" style="margin-top:14px"><table class="list">
    <colgroup><col style="width:11%"><col style="width:17%"><col style="width:22%"><col style="width:14%"><col style="width:14%"><col style="width:10%"><col style="width:12%"></colgroup>
    <tr><th>Height</th><th>Mined</th><th>Miner</th><th class="r">Median fee</th><th class="r">Fees</th><th class="r">TXs</th><th class="r">Size</th></tr>
    ${list.map(b => `<tr><td><a href="#/block/${b.height}">${num(b.height)}</a></td><td title="${when(b.time)}">${ago(b.time)}</td>
      <td>${b.pool ? `<span class="badge pool" title="${poolTip(b)}">${poolName(b)} · ${b.members}</span>` : `<a class="mono small" href="#/address/${esc(b.miner)}">${esc(cut(b.miner, 10, 5))}</a>`}</td>
      <td class="r">${ratePill(b.medianRate)}</td><td class="r">${short(b.fees)} <span class="unit">GEM</span></td><td class="r">${num(b.txs)}</td><td class="r">${bytes(b.size)}</td></tr>`).join("")}
  </table></div>
  <div class="pager">${top < tip ? `<a href="#/blocks/${Math.min(tip, top + 15)}">‹ Newer</a>` : `<span>‹ Newer</span>`}
    ${top - list.length >= 0 ? `<a href="#/blocks/${top - list.length}">Older ›</a>` : `<span>Older ›</span>`}</div>`;
}

/* ---------- Validators ---------- */

async function validators() {
  if (!summary) await loadSummary();
  const { stake: s, validators: list } = await api("validators");
  const final = s.lastfinal ? `<a href="#/block/${s.lastfinal.height}">${num(s.lastfinal.height)}</a>` : "None yet";
  view.innerHTML = `<div class="page-head"><h1>Validators</h1></div>
  <div class="card" style="margin-top:14px"><div class="three">
    <div><div class="v">${final}</div><div class="d">Newest final block</div></div>
    <div><div class="v">${num(s.locked)} GEM</div><div class="d">Locked and counting</div></div>
    <div><div class="v">${num(s.active)}</div><div class="d">Signing now</div></div>
  </div>${s.started ? "" : `<div class="dim small" style="text-align:center;margin-top:10px">Final blocks have not started: they need ${num(s.starttickets)} tickets (now ${num(s.tickets)}) and ${num(s.startlocked)} GEM locked</div>`}</div>
  <div class="card" style="margin-top:14px">${list.length ? `<div style="overflow-x:auto"><table class="list" style="min-width:680px">
    <colgroup><col style="width:34%"><col style="width:16%"><col style="width:12%"><col style="width:14%"><col style="width:12%"><col style="width:12%"></colgroup>
    <tr><th>Validator</th><th class="r">Bond</th><th class="r">Support</th><th class="r">Commission</th><th class="r">Signed</th><th class="r">State</th></tr>
    ${list.map(v => `<tr><td title="${esc(v.id)}">${v.name ? `<b>${esc(v.name)}</b>` : `<span class="dim">No name</span>`} <span class="mono small dim">${esc(v.id.slice(0, 8))}</span></td>
      <td class="r">${num(v.bond)} <span class="unit">GEM</span></td><td class="r">${v.share.toFixed(1)}%</td><td class="r">${+v.commission.toFixed(2)}%</td>
      <td class="r">${v.signed + v.missed ? (100 * v.signed / (v.signed + v.missed)).toFixed(0) + "%" : "New"}</td><td class="r">${v.active ? "Signing" : "Waiting"}</td></tr>`).join("")}
  </table></div>` : `<div class="dim" style="text-align:center">No validators yet</div>`}</div>
  <p class="dim small">Names are chosen by the validators themselves. The code beside a name is part of its id.</p>`;
}

/* ---------- Rewards ---------- */

// The same whole number calculation as the node's: a block pays the coins that are left, divided by 606,624.
const MOST = 44000000 * COIN, DIVISOR = 606624, POINT = 2016;
let plan = null;
function rewardPlan() {
  if (plan) return plan;
  const parts = [0.5, 0.75, 0.9, 0.99, 0.999], reached = [], points = [];
  let left = MOST, h = 0, next = MOST * (1 - parts[0]);
  while (left >= DIVISOR) {
    const pay = Math.floor(left / DIVISOR);
    if (h % POINT === 0) points.push({ h, mined: MOST - left, pay });
    left -= pay;
    h++;
    if (left <= next) { reached.push({ part: parts[reached.length], h, mined: MOST - left, pay }); next = reached.length < parts.length ? MOST * (1 - parts[reached.length]) : -1; }
  }
  points.push({ h, mined: MOST - left, pay: 0 });
  return plan = { points, reached, end: h, total: MOST - left };
}
/** What the miner gets of a reward. The other 10% is for validators, and is only created once final blocks have started. */
const minerPart = pay => pay - Math.floor(pay / 10);
function planAt(height) {
  const p = rewardPlan().points[Math.floor(Math.min(height, rewardPlan().end) / POINT)];
  let left = MOST - p.mined;
  for (let h = p.h; h < height; h++) left -= Math.floor(left / DIVISOR);
  return { mined: MOST - left, pay: Math.floor(left / DIVISOR) };
}

let rewardYears = 30;
async function rewards() {
  await loadSummary();
  const s = summary, p = rewardPlan(), here = planAt(s.height);
  const [stake, real, start] = await Promise.all([api("validators").then(v => v.stake, () => null), api("holders").then(d => d.total, () => here.mined), api("start").catch(() => null)]);
  const time = h => s.tipTime + (h - s.height) * s.blockSeconds;
  const month = h => ym(time(h));
  const year = h => local(time(h)).slice(0, 4);
  const share = v => Math.floor(10000 * v / MOST) / 100, big = v => num(v / COIN);
  const after = [1, 2, 4, 8, 12, 20, 30, 40, 60, 100].map(y => { const h = Math.round(y * 365.25 * 86400 / s.blockSeconds); return { h, ...planAt(h) }; });
  view.innerHTML = `<div class="page-head"><h1>Rewards and supply</h1></div>
  <div class="cards4">
    <div class="card"><div class="d">Reward of a block now</div><div class="v">${gem(minerPart(here.pay), 2)} <span class="unit">GEM</span></div><div class="d">${stake && !stake.started ? `For the miner. Validators: 0 until ${num(stake.starttickets)} tickets` : `For the miner, and ${gem(here.pay / 10, 2)} for validators`}</div></div>
    <div class="card"><div class="d">Mined so far</div><div class="v">${share(real).toFixed(2)}%</div><div class="d">${big(real)} of 44,000,000 GEM</div></div>
    <div class="card"><div class="d">99% mined</div><div class="v">About ${year(p.reached[3].h)}</div><div class="d">Then ${gem(minerPart(p.reached[3].pay), 2)} GEM a block</div></div>
    <div class="card"><div class="d">Last new coin</div><div class="v">About ${year(p.end)}</div><div class="d">Block ${num(p.end)}</div></div>
  </div>
  <div class="ranges" id="ranges">${[["days", "First 30 days"], [30, "30 years"], [60, "60 years"], [0, "To the last coin"]].map(([y, t]) => `<button data-years="${y}">${t}</button>`).join("")}</div>
  <div class="card plot"><div class="legend" id="plot-legend"><span><i style="background:${MINED}"></i>Coins mined <span class="dim">of 44,000,000 GEM</span></span><span><i style="background:${PAY}"></i>Reward per block for the miner <span class="dim">of the first, ${gem(minerPart(p.points[0].pay), 2)} GEM</span></span><span><i class="${stake && !stake.started ? "dash" : ""}" style="color:${VALID}"></i>For validators <span class="dim">${stake && !stake.started ? `0 now, from ${num(stake.starttickets)} tickets on (now ${num(stake.tickets)})` : "a ninth of the miner's"}</span></span></div><canvas id="plot" role="img" aria-label="The coins mined, the reward of a block and the part of it for validators over the years. The tables below have the numbers."></canvas></div>
  <div class="grid">
    <div><div class="section"><h2>When it is mined</h2></div><div class="card"><table class="list"><tr><th>Mined</th><th>About</th><th class="r">Block</th><th class="r">Miner reward</th></tr>
      ${p.reached.map(r => `<tr><td>${+(r.part * 100).toFixed(1)}%</td><td>${month(r.h)}</td><td class="r">${num(r.h)}</td><td class="r">${gem(minerPart(r.pay), 2)}</td></tr>`).join("")}
      <tr><td>All</td><td>${month(p.end)}</td><td class="r">${num(p.end)}</td><td class="r">Fees only</td></tr></table></div></div>
    <div><div class="section"><h2>Year by year</h2></div><div class="card"><table class="list"><tr><th>After</th><th class="r">Miner reward</th><th class="r">Coins mined</th><th class="r">Share</th></tr>
      ${after.map((r, i) => `<tr><td>${[1, 2, 4, 8, 12, 20, 30, 40, 60, 100][i]} year${i ? "s" : ""}</td><td class="r">${short(minerPart(r.pay))}</td><td class="r">${big(r.mined)}</td><td class="r">${share(r.mined).toFixed(2)}%</td></tr>`).join("")}</table></div></div>
  </div>
  <p class="dim small">There can never be more than 44,000,000 GEM. The reward of a block is the coins that are left divided by 606,624: 90% for the miner and 10% for validators. It falls a little with every block and never halves at once. The years are estimates: they expect a block every ${num(s.blockSeconds / 60)} minutes.${stake && !stake.started ? " Until final blocks start, the part of the validators is not created, so fewer coins exist than the plan shows." : ""}</p>`;
  const years = $("#plot-legend").innerHTML;
  const paint = () => {
    if (route !== "rewards" || !$("#plot")) return;
    document.querySelectorAll("#ranges button").forEach(b => { const on = b.dataset.years === String(rewardYears); b.classList.toggle("on", on); b.setAttribute("aria-pressed", on); });
    const legend = $("#plot-legend");
    if (rewardYears === "days") {
      legend.innerHTML = `<span><i style="background:${MINED}"></i>Coins mined</span><span><i style="background:${PAY}"></i>Reward per block for the miner</span><span><i style="background:${VALID}"></i>For validators</span><span class="dim">Dashed: expected. ${place()} time</span>`;
      return plotFirst($("#plot"), { start, opened: s.network === "main" ? OPENED : 0, height: s.height, tip: s.tipTime, seconds: s.blockSeconds, real, started: !stake || stake.started });
    }
    legend.innerHTML = years;
    const last = rewardYears ? Math.min(p.end, s.height + rewardYears * 365.25 * 86400 / s.blockSeconds) : p.end;
    const pts = p.points.filter(q => q.h <= last), now = { h: s.height, ...here };
    plotRewards($("#plot"), p.points.filter(q => q.h <= last), last, { h: s.height, ...here }, time, p.reached.filter(r => r.h <= last && r.part <= 0.99), !stake || stake.started);
  };
  $("#ranges").onclick = e => { const b = e.target.closest("button"); if (b) { rewardYears = b.dataset.years === "days" ? "days" : +b.dataset.years; hideTip(); paint(); } };
  window.onresize = paint;
  paint();
}

// All lines are parts of a whole, so that they share one scale: the reward follows from the coins that are left.
const MINED = "#1d9e75", PAY = "#c98500", VALID = "#8b7cf0";
/** The line of the validators is dashed as long as their part is not created. */
function plotRewards(canvas, pts, last, now, time, marks, started) {
  const narrow = innerWidth < 600, first = minerPart(Math.floor(MOST / DIVISOR));
  canvas.style.height = narrow ? "280px" : "400px";
  const { g, w, h } = sharp(canvas), left = 44, right = 14, top = 18, bottom = 26;
  const X = b => left + (w - left - right) * b / last, Y = v => top + (h - top - bottom) * (1 - v);
  const mined = q => q.mined / MOST, pay = q => minerPart(q.pay) / first, valid = q => q.pay / 10 / first, yearOf = b => +local(time(b)).slice(0, 4);
  g.font = "12px system-ui, sans-serif";
  g.lineWidth = 1;
  for (const v of [0, .25, .5, .75, 1]) {
    g.strokeStyle = "#2d3150"; g.fillStyle = "#9aa0b8"; g.textAlign = "right";
    g.beginPath(); g.moveTo(left, Math.round(Y(v)) + .5); g.lineTo(w - right, Math.round(Y(v)) + .5); g.stroke();
    g.fillText(v * 100 + "%", left - 8, Y(v) + 4);
  }
  const start = yearOf(0) + 1, end = yearOf(last), step = [5, 10, 25, 50].find(n => (end - start) / n <= Math.max(3, w / 90)) || 50;
  g.textAlign = "center";
  for (let y = Math.ceil(start / step) * step; y <= end; y += step) {
    const x = X(now.h + (Date.UTC(y, 0, 1) / 1000 - time(now.h)) / (time(1) - time(0)));
    if (x > left + 12 && x < w - 16) g.fillText(y, x, h - 6);
  }
  const dot = (b, v, colour, r) => { g.beginPath(); g.arc(X(b), Y(v), r, 0, 7); g.fillStyle = colour; g.fill(); g.strokeStyle = "#1d1f31"; g.lineWidth = 2; g.stroke(); };
  const say = (text, b, v, dx, dy) => { g.fillStyle = "#fff"; g.textAlign = "left"; g.fillText(text, X(b) + dx, Y(v) + dy); };
  for (const [value, colour] of [[valid, VALID], [pay, PAY], [mined, MINED]]) {
    g.beginPath(); pts.forEach((q, i) => i ? g.lineTo(X(q.h), Y(value(q))) : g.moveTo(X(q.h), Y(value(q))));
    g.setLineDash(value === valid && !started ? [7, 5] : []);
    g.strokeStyle = colour; g.lineWidth = 2; g.lineJoin = "round"; g.stroke();
  }
  g.setLineDash([]);
  dot(now.h, valid(now), VALID, 5);
  dot(now.h, pay(now), PAY, 5); say(`Now ${gem(minerPart(now.pay), 2)} GEM`, now.h, pay(now), 12, 1);
  dot(now.h, mined(now), MINED, 5);
  // Only the marks that have room for their words.
  let edge = -1e9;
  for (const m of marks) {
    if (X(m.h) - edge < (narrow ? 88 : 60) || X(m.h) > w - right - 80) continue;
    edge = X(m.h);
    dot(m.h, pay(m), PAY, 5); dot(m.h, mined(m), MINED, 5);
    // Later the line of the validators is too close to the bottom for words.
    if (m.part <= .75) { dot(m.h, valid(m), VALID, 5); say(`${gem(m.pay / 10, 2)} GEM${m.part === .5 && !narrow ? " for validators" : ""}`, m.h, valid(m), 6, -10); }
    if (m.part === .5) say(`50% in ${yearOf(m.h)}, ${gem(minerPart(m.pay), 2)} GEM`, m.h, .5, 14, 4);
    else { say(`${+(m.part * 100).toFixed(1)}% in ${yearOf(m.h)}`, m.h, mined(m), 6, 20); say(`${gem(minerPart(m.pay), 2)} GEM`, m.h, pay(m), 6, -10); }
  }
  const picture = g.getImageData(0, 0, canvas.width, canvas.height);
  const clear = () => { g.putImageData(picture, 0, 0); hideTip(); };
  canvas.onpointerleave = clear;
  canvas.onpointerdown = canvas.onpointermove = e => {
    const x = e.clientX - canvas.getBoundingClientRect().left;
    clear();
    if (x < left || x > w - right) return;
    const b = Math.round(last * (x - left) / (w - left - right)), q = { h: b, ...planAt(b) };
    g.beginPath(); g.moveTo(X(b), top); g.lineTo(X(b), h - bottom); g.strokeStyle = "#6b7090"; g.lineWidth = 1; g.stroke();
    dot(b, valid(q), VALID, 5); dot(b, pay(q), PAY, 5); dot(b, mined(q), MINED, 5);
    showTip(e, `<b>${ym(time(b))}</b><br>${short(minerPart(q.pay))} GEM per block for the miner<br>${short(q.pay / 10)} GEM for validators${started ? "" : ", once they are active"}<br>${num(q.mined / COIN)} GEM mined, ${(Math.floor(10000 * q.mined / MOST) / 100).toFixed(2)}%<br><span class="dim">Block ${num(b)}</span>`);
  };
}

// The programs of the main network could be downloaded from 24 December 2026, 14:30 UTC: 23:30 in Tokyo.
const OPENED = 1798122600;
/** The first 30 days, in GEM: the coins above, the reward of a block below. Two scales, so two charts over the same days. */
function plotFirst(canvas, { start, opened, height, tip, seconds, real, started }) {
  const birth = start ? start.birth : tip - height * seconds, zero = Math.max(birth, opened); // the chart starts here
  const narrow = innerWidth < 600, date = t => Math.floor((t + ahead(t)) / 86400), end = (date(zero) + 30) * 86400 - ahead(zero + 30 * 86400) - 1, until = Math.min(tip, end);
  canvas.style.height = narrow ? "420px" : "480px";
  const { g, w, h } = sharp(canvas), tiny = w < 310, left = narrow ? 52 : 62, right = 16, top = 20, bottom = 26, gap = 44;
  const low = h - bottom, split = top + Math.round((low - top - gap) * .6), second = split + gap;
  // The blocks so far have their own time; a clock that ran back is held at the time before. Those to come follow at the usual pace.
  const times = [];
  if (start) for (const a of start.after.slice(0, height + 1)) times.push(Math.max(birth + a, times.length ? times[times.length - 1] : 0));
  else for (let b = 0; b <= height; b++) times.push(birth + b * seconds);
  const blockAt = t => {
    if (t > tip) return height + Math.floor((t - tip) / seconds);
    let a = 0, z = times.length - 1;
    while (a < z) { const m = (a + z + 1) >> 1; if (times[m] <= t) a = m; else z = m - 1; }
    return a;
  };
  const planned = planAt(height).mined, share = planned ? real / planned : 1;
  const mined = b => { const m = planAt(b).mined; return b <= height ? m * share : real + (m - planned) * (started ? 1 : .9); };
  // Block 0 paid nothing. planAt(b) gives what the block after b pays.
  const pay = b => b < 1 ? 0 : planAt(b - 1).pay;
  const most = mined(blockAt(end)), step = [2.5e4, 5e4, 1e5, 2e5, 2.5e5, 5e5, 1e6].map(n => n * COIN).find(n => most / n <= 6) || 1e6 * COIN, max = Math.ceil(most / step) * step, high = 80 * COIN;
  const X = t => left + (w - left - right) * (t - zero) / (end - zero), Y = v => top + (split - top) * (1 - v / max), R = v => second + (low - second) * (1 - v / high);
  // By the calendar of the time zone: the first date is day 1, the next date is day 2.
  const dayNumber = t => date(t) - date(zero) + 1;
  g.font = "12px system-ui, sans-serif"; g.lineWidth = 1;
  const rule = (y, text) => { g.strokeStyle = "#2d3150"; g.beginPath(); g.moveTo(left, Math.round(y) + .5); g.lineTo(w - right, Math.round(y) + .5); g.stroke(); g.fillStyle = "#9aa0b8"; g.textAlign = "right"; g.fillText(text, left - 8, y + 4); };
  for (let v = 0; v <= max; v += step) rule(Y(v), num(v / COIN));
  for (const v of [0, 20, 40, 60, 80]) rule(R(v * COIN), v);
  g.textAlign = "left"; g.fillStyle = "#9aa0b8"; g.fillText("GEM per block", left, second - 9);
  g.textAlign = "center";
  for (let d = 0; d < 30; d += tiny ? 15 : narrow ? 10 : 5) g.fillText(ymd(zero + d * 86400), X(zero + d * 86400), h - 6);
  g.fillText(ymd(end), w - right - 14, h - 6);
  const line = (from, to, y, colour, dashed) => {
    if (to <= from) return;
    g.beginPath(); for (let i = 0; i <= 200; i++) { const at = from + (to - from) * i / 200; i ? g.lineTo(X(at), y(at)) : g.moveTo(X(at), y(at)); }
    g.setLineDash(dashed ? [7, 5] : []); g.strokeStyle = colour; g.lineWidth = 2; g.lineJoin = "round"; g.stroke(); g.setLineDash([]);
  };
  const dot = (t, y, colour) => { g.beginPath(); g.arc(X(t), y, 5, 0, 7); g.fillStyle = colour; g.fill(); g.strokeStyle = "#1d1f31"; g.lineWidth = 2; g.stroke(); };
  const say = (text, x, y, align = "left") => { g.fillStyle = "#fff"; g.textAlign = align; g.fillText(text, x, y); };
  const M = t => Y(mined(blockAt(t))), P = t => R(minerPart(pay(blockAt(t)))), V = t => R(pay(Math.max(1, blockAt(t))) / 10), none = () => R(0);
  line(zero, until, M, MINED); line(until, end, M, MINED, true);
  const paid = Math.max(zero, times[1] ?? zero);
  g.beginPath(); g.moveTo(X(zero), R(0)); g.lineTo(X(paid), R(0)); g.lineTo(X(paid), P(paid)); g.strokeStyle = PAY; g.lineWidth = 2; g.stroke();
  line(paid, until, P, PAY); line(until, end, P, PAY, true);
  if (!started) { line(zero, until, none, VALID); line(until, end, V, VALID, true); }
  dot(zero, Y(0), MINED); say(`${ymd(zero)} ${hm(zero)}: 0 GEM`, X(zero) - 4, Y(0) + 18);
  dot(zero, R(0), PAY);
  if (tip < end) {
    dot(until, M(until), MINED); say(`Now ${num(real / COIN)} GEM${narrow ? "" : `, block ${num(height)}`}`, X(until) + (X(until) < w * .5 ? 12 : -12), M(until) + (X(until) < w * .5 ? 12 : -8), X(until) < w * .5 ? "left" : "right");
    dot(until, P(until), PAY); say(`Now ${gem(minerPart(pay(height)), 2)} GEM`, Math.min(X(until) + 2, w - right - (tiny ? 150 : 190)), P(until) + 20);
    if (!started) { dot(until, R(0), VALID); say(`${gem(pay(height) / 10, 2)} GEM${narrow ? ", once active" : " for validators, once they are active"}`, X(until) + 12, V(until) - 8); }
  }
  const last = blockAt(end);
  dot(end - 1, M(end), MINED); say(`${tip < end ? "About " : ""}${num(tip < end ? Math.round(most / COIN / 1000) * 1000 : most / COIN)} GEM${tiny ? "" : " on day 30"}`, X(end) - 12, M(end) - 8, "right");
  dot(end - 1, P(end), PAY); if (!tiny || until > end - 1 || X(until) < w * .4) say(`${gem(minerPart(pay(last)), 2)} GEM`, X(end) - 4, P(end) + 20, "right");
  const picture = g.getImageData(0, 0, canvas.width, canvas.height);
  const clear = () => { g.putImageData(picture, 0, 0); hideTip(); };
  canvas.onpointerleave = clear;
  canvas.onpointerdown = canvas.onpointermove = e => {
    const x = e.clientX - canvas.getBoundingClientRect().left;
    clear();
    if (x < left - 6 || x > w - right + 6) return;
    const at = Math.max(zero, Math.min(end, zero + (end - zero) * (x - left) / (w - left - right))), b = blockAt(at), ahead = at > tip;
    const t = ahead ? at : Math.max(zero, times[b]); // a block that is there shows its own time
    g.strokeStyle = "#6b7090"; g.lineWidth = 1; g.beginPath(); g.moveTo(X(t), top); g.lineTo(X(t), split); g.moveTo(X(t), second); g.lineTo(X(t), low); g.stroke();
    dot(t, M(t), MINED); dot(t, R(minerPart(pay(b))), PAY);
    showTip(e, `<b>${ymd(t)} ${hm(t)}</b><br><span class="dim">${place()} time, day ${dayNumber(t)}</span><br>${ahead ? "About " : ""}${num(mined(b) / COIN)} GEM mined<br>${gem(minerPart(pay(b)), 2)} GEM per block for the miner<br><span class="dim">${ahead ? "Expected, about block" : "Block"} ${num(b)}${b === 0 && opened ? ", downloads open" : ""}</span>`);
  };
}

/* ---------- Holders ---------- */

async function holders() {
  if (!summary) await loadSummary();
  const d = await api("holders"), part = v => d.total ? 100 * v / d.total : 0;
  const kinds = { bond: "Validator bond", stake: "Locked stake", vault: "Vault" };
  view.innerHTML = `<div class="page-head"><h1>Holders</h1></div>
  <div class="cards4 cards5">
    <div class="card"><div class="d">Mined so far</div><div class="v">${num(d.total / COIN)} <span class="unit">GEM</span></div><div class="d">${(Math.floor(10000 * d.total / MOST) / 100).toFixed(2)}% of the max supply</div></div>
    <div class="card"><div class="d">Max supply</div><div class="v">${num(MOST / COIN)} <span class="unit">GEM</span></div><div class="d">Never more</div></div>
    <div class="card"><div class="d">Holders</div><div class="v">${num(d.count)}</div></div>
    <div class="card"><div class="d">In the 10 largest</div><div class="v">${part(d.top10).toFixed(1)}%</div></div>
    <div class="card"><div class="d">Locked</div><div class="v">${num((d.staked + (d.bonds ?? 0)) / COIN)} <span class="unit">GEM</span></div>${d.bonds ? `<div class="d">${num(d.bonds / COIN)} validator bond, ${num(d.staked / COIN)} stake</div>` : ""}</div>
  </div>
  <div class="section"><h2>${d.count > d.list.length ? `The ${d.list.length} largest` : "All addresses"}</h2><span class="dim small">At block ${num(d.height)}</span></div>
  <div class="card"><table class="list holders"><tr><th class="n">#</th><th>Address</th><th class="r b">Balance</th><th class="r s">Share</th></tr>
    ${d.list.map((h, i) => `<tr><td class="n dim">${i + 1}</td><td><a class="mono small" href="#/address/${esc(h.address)}" title="${esc(h.address)}">${cut(h.address, 10, 6)}</a>${kinds[h.kind] ? ` <span class="badge ${h.kind}">${kinds[h.kind]}</span>` : ""}</td>
      <td class="r b">${gem(h.balance, 2)}</td><td class="r s">${part(h.balance).toFixed(2)}%<div class="part"><i style="width:${part(h.balance)}%"></i></div></td></tr>`).join("")}
  </table></div>
  <p class="dim small">An address is not a person: one person can have many addresses, and a pool or an exchange holds coins of many people. GEM in contract accounts are not in this list.</p>`;
}

/* ---------- Block ---------- */

function copyable(text) {
  return `<span>${esc(text)}</span><button class="copy-btn" data-copy="${esc(text)}">Copy</button>`;
}
document.addEventListener("click", e => {
  const b = e.target.closest("[data-copy]");
  if (!b) return;
  navigator.clipboard?.writeText(b.dataset.copy).then(() => { b.textContent = "Copied"; setTimeout(() => b.textContent = "Copy", 1500); });
});

const rows = list => `<table>${list.map(([k, v]) => `<tr><td>${k}</td><td>${v}</td></tr>`).join("")}</table>`;

async function block(id, page) {
  const d = await api(`block/${encodeURIComponent(id)}?page=${Number(page) || 0}`);
  const b = d.block, pages = Math.ceil(d.txCount / 25), p = d.page;
  const miner = b.pool
    ? `<span class="badge pool" title="${poolTip(b)}">${poolName(b)}</span> paid ${num(b.members)} member${b.members === 1 ? "" : "s"}`
    : d.paid.length ? `<a class="mono" href="#/address/${esc(d.paid[0].address)}" title="${esc(d.paid[0].address)}">${esc(cut(d.paid[0].address, 14, 10))}</a>` : "—";
  view.innerHTML = `
  <div class="page-head">
    <a class="arrow ${b.height > 0 ? "" : "off"}" href="#/block/${b.height - 1}" title="Previous block">‹</a>
    <h1>Block ${num(b.height)}</h1>
    <a class="arrow ${d.next ? "" : "off"}" href="#/block/${b.height + 1}" title="Next block">›</a>
    <div class="copy">${copyable(b.hash)}</div>
  </div>
  <div class="facts">
    ${rows([["Hash", `<span class="mono small" title="${esc(b.hash)}">${esc(cut(b.hash, 20, 20))}</span>`], ["Timestamp", `${when(b.time)} <span class="dim">(${ago(b.time)})</span>`],
      ["Size", bytes(b.size)], ["Weight", `${num(d.weight)} WU`], ["Transactions", num(b.txs)], ["Confirmations", num(d.confirmations)]])}
    ${rows([["Fee span", b.txs > 1 ? `${rate(b.minRate)} - ${rate(b.maxRate)} <span class="unit">ors/vB</span>` : "No payments"], ["Median fee", ratePill(b.medianRate)],
      ["Total fees", `${gem(b.fees)} <span class="unit">GEM</span>`], ["Reward + fees", `${gem(b.reward)} <span class="unit">GEM</span>`], ["Miner", miner],
      ["Difficulty", d.difficulty.toPrecision(6)], ["Nonce", `<span class="mono">${d.nonce.toString(16).padStart(8, "0")}</span> · bits <span class="mono">${esc(d.bits)}</span>`]])}
  </div>
  <div class="section"><h2>${num(d.txCount)} transaction${d.txCount === 1 ? "" : "s"}</h2><span class="dim small">${pages > 1 ? `Page ${p + 1} of ${pages}` : ""}</span></div>
  ${d.txs.map(t => txBox(t)).join("")}
  ${pages > 1 ? `<div class="pager">${p > 0 ? `<a href="#/block/${b.height}/${p - 1}">‹ Previous</a>` : `<span>‹ Previous</span>`}${p + 1 < pages ? `<a href="#/block/${b.height}/${p + 1}">Next ›</a>` : `<span>Next ›</span>`}</div>` : ""}`;
}

/* ---------- Transaction ---------- */

/** ML-DSA-44, and for a vault SLH-DSA too. */
const safe = i => i.signature === "ML-DSA-44" || i.signature === "ML-DSA-44 + SLH-DSA";

function txBox(t, me) {
  const ins = t.coinbase
    ? `<div class="io"><span>Coinbase <span class="sig">New coins of this block</span></span><span class="amt">${gem(t.value)} <span class="unit">GEM</span></span></div>`
    : t.settlement
    ? `<div class="io"><span>Payouts <span class="sig">Daily rewards of validators, and GEM moved out of contract accounts</span></span><span class="amt">${gem(t.value)} <span class="unit">GEM</span></span></div>`
    : t.ins.map(i => `<div class="io ${me && i.address === me ? "me" : ""}"><span class="addr">${i.address ? `<a href="#/address/${esc(i.address)}">${esc(i.address)}</a>` : `<a href="#/tx/${esc(i.prevTx)}">${cut(i.prevTx)}:${i.prevN}</a>`}
        <span class="sig">${safe(i) ? `<span class="badge">${esc(i.signature)}</span> quantum-resistant ${i.signature.includes("+") ? "signatures" : "signature"} · ${num(i.witnessBytes)} bytes` : esc(i.signature)}</span></span>
        <span class="amt">${gem(i.value)} <span class="unit">GEM</span></span></div>`).join("");
  const outs = t.outs.map(o => `<div class="io ${me && o.address === me ? "me" : ""}"><span class="addr">${o.kind === "call" ? `<a href="#/account/${esc(o.address)}">${esc(o.address)}</a><span class="sig"><span class="badge">Contract call</span></span>` : o.address ? `<a href="#/address/${esc(o.address)}">${esc(o.address)}</a>` : o.kind === "data" ? `<span class="dim">OP_RETURN data</span>` : `<span class="dim">${esc(o.kind)}</span>`}
      ${o.kind === "call" ? "" : o.spentBy ? `<span class="sig">Spent in <a href="#/tx/${o.spentBy}">${cut(o.spentBy)}</a></span>` : o.address ? `<span class="sig">Unspent</span>` : ""}${o.kind === "stake" || o.kind === "bond" ? ` <span class="sig"><span class="badge ${o.kind}">${o.kind === "bond" ? "Validator bond" : "Locked stake"}</span></span>` : ""}</span>
      <span class="amt">${gem(o.value)} <span class="unit">GEM</span></span></div>`).join("");
  let net = null;
  if (me) net = t.outs.filter(o => o.address === me).reduce((a, o) => a + o.value, 0) - t.ins.filter(i => i.address === me).reduce((a, i) => a + i.value, 0);
  return `<div class="tx">
    <div class="tx-head"><a href="#/tx/${t.id}">${t.id}</a><span class="dim">${t.height < 0 ? "In the mempool" : when(t.time)}</span></div>
    <div class="tx-body"><div>${ins}</div><div class="arrow">➜</div><div>${outs}</div></div>
    <div class="tx-foot"><span>${t.coinbase ? `<span class="dim">Block reward</span>` : t.settlement ? `<span class="dim">Payouts, no fee</span>` : t.stake ? `<span class="dim">Stake paid back</span>` : `${ratePill(t.rate)} <span class="dim">– ${num(t.fee)} ors fee</span>`}</span>
      <span style="display:flex;gap:8px">${t.height < 0 ? `<span class="pill wait">Unconfirmed</span>` : `<span class="pill" style="background:#2d3150">${num(t.confirmations)} confirmation${t.confirmations === 1 ? "" : "s"}</span>`}
      ${net === null ? `<span class="pill">${gem(t.value)} GEM</span>` : `<span class="pill ${net < 0 ? "minus" : ""}">${net > 0 ? "+" : ""}${gem(net)} GEM</span>`}</span></div>
  </div>`;
}

async function tx(id) {
  const t = await api("tx/" + encodeURIComponent(id));
  const signed = t.ins.filter(safe).length;
  view.innerHTML = `
  <div class="page-head"><h1>Transaction</h1><div class="copy">${copyable(t.id)}</div></div>
  <div class="facts">
    ${rows([["Status", t.height < 0 ? `<span class="badge wait">Waiting in the mempool</span>` : `Confirmed in block <a href="#/block/${t.height}">${num(t.height)}</a>`],
      ["Timestamp", t.time ? `${when(t.time)} <span class="dim">(${ago(t.time)})</span>` : "—"],
      ["Confirmations", num(t.confirmations)],
      ["Amount", `${gem(t.value)} <span class="unit">GEM</span>`]])}
    ${rows([["Fee", t.coinbase ? "None, this pays the miner" : t.settlement ? "None, the block makes it" : t.stake ? "Not shown, this pays a stake back with its reward" : `${num(t.fee)} <span class="unit">ors</span> · ${gem(t.fee)} <span class="unit">GEM</span>`],
      ["Fee rate", t.coinbase || t.settlement || t.stake ? "—" : ratePill(t.rate)],
      ["Size", `${num(t.size)} B · virtual ${num(t.vsize)} vB`],
      ["Signatures", t.coinbase ? "None, new coins" : t.settlement ? "None, the block pays out what contracts moved out" : signed === t.ins.length ? [...new Set(t.ins.map(i => i.signature))].map(s => `<span class="badge">${esc(s)}</span>`).join(" ") + ` ${signed} quantum-resistant` : `${signed} of ${t.ins.length} quantum-resistant`]])}
  </div>
  <div id="call"></div>
  <div class="section"><h2>Inputs and outputs</h2></div>
  ${txBox(t)}`;
  if (t.outs.some(o => o.kind === "call") && t.height >= 0) {
    try {
      const c = await api("call/" + t.id), box = document.getElementById("call");
      if (box) box.innerHTML = callFacts(c);
    } catch { }
  }
  if (t.height < 0) timer = setInterval(async () => { try { const n = await api("tx/" + t.id); if (n.height >= 0) render(); } catch { } }, 5000);
}

/* ---------- Contracts ---------- */

const acct = a => a ? `<a class="mono small" href="#/account/${esc(a)}" title="${esc(a)}">${esc(cut(a, 8, 6))}</a>` : "—";
const callStatus = s => s === "success" ? `<span class="badge">Worked</span>` : `<span class="badge bad">Failed</span> <span class="dim">${esc(s)}</span>`;

function tokenAmount(v, token) {
  if (!token) return esc(v);
  const d = token.decimals, s = String(v).padStart(d + 1, "0");
  const whole = BigInt(s.slice(0, s.length - d)).toLocaleString("en-US"), frac = d ? s.slice(s.length - d).replace(/0+$/, "") : "";
  return `${whole}${frac ? "." + frac : ""} ${esc(token.symbol)}`;
}

function callFacts(c) {
  const events = c.logs.length ? c.logs.map(l => l.transfer
    ? `Transfer ${tokenAmount(l.transfer.amount, l.transfer.token)} from ${acct(l.transfer.from)} to ${acct(l.transfer.to)}`
    : `Event of ${acct(l.contract)} <span class="dim">(${l.topics.length} topics, ${l.data.length / 2} bytes)</span>`).join("<br>") : "None";
  const paid = c.withdrawals.length ? c.withdrawals.map(w => `${gem(w.amount)} <span class="unit">GEM</span> in the settlement of the block`).join("<br>") : "None";
  return `<div class="section"><h2>Contract call</h2>${callStatus(c.status)}</div>
  <div class="facts">
    ${rows([["Caller", acct(c.from)], ["Contract", c.to === "0x0000000000000000000000000000000000000000" ? "A new contract" : acct(c.to)],
      ["New contract", c.created ? acct(c.created) : "—"], ["GEM in", `${gem(c.gemIn)} <span class="unit">GEM</span>`], ["GEM sent with it", `${gem(c.value)} <span class="unit">GEM</span>`]])}
    ${rows([["Gas used", num(c.gasUsed)], ["Unused gas back", `${gem(c.gasRefund)} <span class="unit">GEM</span>`],
      ["Storage deposit", `${gem(c.deposit)} <span class="unit">GEM</span>${c.deposit < 0 ? ` <span class="dim">(given back)</span>` : ""}`], ["Events", events], ["Paid out", paid]])}
  </div>`;
}

async function account(a) {
  const d = await api("account/" + encodeURIComponent(a));
  const kind = d.closed ? "Closed: the contract deleted itself" : !d.exists ? "Not used yet" : d.codeSize > 0 ? (d.token ? `BIT-44 token · ${esc(d.token.name)} (${esc(d.token.symbol)})` : "Contract") : "Account of a key";
  view.innerHTML = `
  <div class="page-head"><h1>Account</h1><div class="copy">${copyable(d.account)}</div></div>
  <div class="cards4">
    <div class="card"><div class="d">Kind</div><div class="v small-v">${kind}</div></div>
    <div class="card"><div class="d">GEM</div><div class="v">${gem(d.balance)} <span class="unit">GEM</span></div></div>
    <div class="card"><div class="d">Code</div><div class="v">${d.codeSize ? num(d.codeSize) + " <span class=\"unit\">bytes</span>" : "None"}</div></div>
    <div class="card"><div class="d">Calls to it</div><div class="v">${num(d.callCount)}</div></div>
  </div>
  ${d.token ? `<div class="facts">${rows([["BIT-44 token", `${esc(d.token.name)} (${esc(d.token.symbol)})`], ["Decimals", num(d.token.decimals)], ["Supply", d.token.supply ? tokenAmount(d.token.supply, d.token) : "—"]])}${rows([["Picture", d.token.link ? `<span class="mono small">${esc(d.token.link)}</span>` : "None"], ["Nonce", num(d.nonce)], ["State root", `<span class="mono small" title="${esc(d.stateRoot)}">${esc(cut(d.stateRoot, 10, 8))}</span>`]])}</div>`
    : `<div class="facts">${rows([["Nonce", num(d.nonce)]])}${rows([["State root", `<span class="mono small" title="${esc(d.stateRoot)}">${esc(cut(d.stateRoot, 10, 8))}</span>`]])}</div>`}
  <div class="section"><h2>${d.calls.length ? "Calls to this account" : "No calls to it yet"}</h2>${d.callCount > d.calls.length ? `<span class="dim small">The newest ${d.calls.length}</span>` : ""}</div>
  ${d.calls.length ? `<table class="list"><tr><th style="width:110px">Block</th><th>Transaction</th><th style="width:150px">Caller</th><th style="width:120px" class="r">Gas</th><th style="width:150px" class="r">Result</th></tr>
    ${d.calls.map(c => `<tr><td>${c.height < 0 ? "Waiting" : `<a href="#/block/${c.height}">${num(c.height)}</a>`}</td><td><a class="mono small" href="#/tx/${c.id}">${cut(c.id, 12, 8)}</a></td>
      <td>${c.receipt ? acct(c.receipt.from) : "—"}</td><td class="r">${c.receipt ? num(c.receipt.gasUsed) : "—"}</td><td class="r">${c.receipt ? callStatus(c.receipt.status) : "—"}</td></tr>`).join("")}</table>` : ""}`;
}

/* ---------- Address ---------- */

async function address(a) {
  const d = await api("address/" + encodeURIComponent(a));
  view.innerHTML = `
  <div class="page-head"><h1>Address</h1><div class="copy">${copyable(d.address)}</div></div>
  <div class="cards4">
    <div class="card"><div class="d">Balance</div><div class="v">${gem(d.balance)} <span class="unit">GEM</span></div></div>
    <div class="card"><div class="d">Total received</div><div class="v">${gem(d.received)} <span class="unit">GEM</span></div></div>
    <div class="card"><div class="d">Total sent</div><div class="v">${gem(d.sent)} <span class="unit">GEM</span></div></div>
    <div class="card"><div class="d">Transactions</div><div class="v">${num(d.txCount)}</div></div>
  </div>
  <div class="section"><h2>${d.txCount ? `${num(d.txCount)} transaction${d.txCount === 1 ? "" : "s"}` : "No transactions yet"}</h2>${d.txCount > d.txs.length ? `<span class="dim small">The newest ${d.txs.length}</span>` : ""}</div>
  ${d.txs.map(t => txBox(t, d.address)).join("")}
  <p class="dim small">Payments still waiting in the mempool show here once they are in a block.</p>`;
}
