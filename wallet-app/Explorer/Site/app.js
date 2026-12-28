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
const when = t => new Date(t * 1000).toLocaleString("en-GB", { year: "numeric", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit" });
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
  const page = { home: home, blocks: () => blocks(parts[1]), validators: validators, block: () => block(parts[1], parts[2]), tx: () => tx(parts[1]), address: () => address(parts[1]), account: () => account(parts[1]) }[route];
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
    <div><div class="label">Difficulty and block time</div><div class="card" id="pace"></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center">Next block <span class="dim small" id="next-info"></span></div>
      <div class="goggles" id="goggles"><canvas></canvas><div class="empty" hidden>The next block is empty: no payments are waiting</div></div></div></div>
    <div><div class="card" id="stats"></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center;margin-bottom:6px"><a href="#/blocks">Recent blocks</a></div><table class="list" id="recent-blocks"></table></div></div>
    <div><div class="card"><div class="stat-title" style="text-align:center;margin-bottom:6px">Recent transactions</div><table class="list" id="recent-txs"></table></div></div>
  </div>`;
  paintHome();
  timer = setInterval(async () => {
    if (route !== "home") return;
    try { await loadSummary(); paintHome(); } catch (x) { notice("The explorer does not answer. Is bitgem-explorer still running?", true); }
  }, 3000);
}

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
    <div class="priority"><span>No priority</span><span>Low priority</span><span>Medium priority</span><span>High priority</span></div>
    <div class="fees4">${[f.none, f.low, f.medium, f.high].map(v => `<div><div class="v">${ratePill(v)}</div><div class="g">${typ(v)}</div></div>`).join("")}</div>
    <div class="dim small" style="text-align:center;margin-top:10px">Below: the fee of a usual payment, ${num(s.typicalVSize)} vB</div>`;

  const p = s.pace, part = Math.min(100, sinceTip / s.blockSeconds * 100);
  const change = p.change * 100;
  $("#pace").innerHTML = `
    <div class="bar" title="Time since the last block, against ${s.blockSeconds / 60} minutes"><i style="width:${part.toFixed(1)}%"></i>${part >= 100 ? "" : `<b style="left:calc(${part.toFixed(1)}% - 4px)"></b>`}</div>
    <div class="three">
      <div><div class="v">~${(p.seconds / 60).toFixed(1)} minutes</div><div class="d">Average block time</div></div>
      <div><div class="v ${change > 0.005 ? "good" : change < -0.005 ? "bad" : ""}">${change > 0.005 ? "▲" : change < -0.005 ? "▼" : ""} ${Math.abs(change).toFixed(2)} %</div><div class="d">Difficulty, ${p.blocks} blocks</div></div>
      <div><div class="v">${short(s.reward)} GEM</div><div class="d">Block reward now</div></div>
    </div>
    <div class="dim small" style="text-align:center;margin-top:10px">The difficulty follows every block (LWMA) · ${fmtSpeed(s.speed)}</div>`;

  const m = s.mempool, used = m.limit ? Math.min(100, m.usage / m.limit * 100) : 0;
  $("#stats").innerHTML = `
    <div class="three" style="margin-top:0">
      <div><div class="stat-title">Minimum fee</div><div class="v" style="margin-top:6px">${ratePill(m.minimum)}</div></div>
      <div><div class="stat-title">Memory usage</div><div class="mem-bar"><i style="width:${used.toFixed(1)}%"></i><span>${bytes(m.usage)} / ${bytes(m.limit)}</span></div></div>
      <div><div class="stat-title">Unconfirmed</div><div class="v" style="margin-top:6px">${num(m.count)} <span class="unit">TXs</span></div></div>
    </div>
    <div class="stat-title" style="text-align:center;margin:18px 0 4px">Incoming transactions</div>
    <canvas id="incoming" height="230"></canvas>
    <div class="dim small" style="text-align:center">New payments per second, the last hour</div>`;
  drawIncoming($("#incoming"), s.history);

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

function drawIncoming(canvas, history) {
  canvas.style.height = "230px";
  const { g, w, h } = sharp(canvas);
  const pts = history.slice(1);
  const left = 44, bottom = 22, top = 10, max = Math.max(1, ...pts.map(p => p.i)) * 1.15;
  g.font = "12px system-ui, sans-serif";
  g.strokeStyle = "#2d3150"; g.fillStyle = "#6b7090"; g.setLineDash([2, 3]);
  for (let k = 0; k <= 4; k++) {
    const y = top + (h - top - bottom) * k / 4;
    g.beginPath(); g.moveTo(left, y); g.lineTo(w, y); g.stroke();
    g.fillText((max * (1 - k / 4)).toFixed(max < 4 ? 1 : 0), 4, y + 4);
  }
  g.setLineDash([]);
  if (pts.length < 2) { g.fillText("Collecting, a point every 10 seconds…", left + 10, h / 2); return; }
  const t0 = pts[0].t, t1 = pts[pts.length - 1].t, span = Math.max(1, t1 - t0);
  const X = t => left + (w - left - 6) * (t - t0) / span, Y = v => top + (h - top - bottom) * (1 - v / max);
  g.beginPath();
  pts.forEach((p, k) => k ? g.lineTo(X(p.t), Y(p.i)) : g.moveTo(X(p.t), Y(p.i)));
  g.strokeStyle = "#2fc292"; g.lineWidth = 2; g.stroke();
  g.fillStyle = "#6b7090";
  for (const t of [t0, t0 + span / 2, t1]) {
    const label = new Date(t * 1000).toLocaleTimeString("en-GB", span < 600 ? { hour: "2-digit", minute: "2-digit", second: "2-digit" } : { hour: "2-digit", minute: "2-digit" });
    g.fillText(label, Math.min(w - g.measureText(label).width - 2, Math.max(left, X(t) - g.measureText(label).width / 2)), h - 5);
  }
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
      ${o.kind === "call" ? "" : o.spentBy ? `<span class="sig">Spent in <a href="#/tx/${o.spentBy}">${cut(o.spentBy)}</a></span>` : o.address ? `<span class="sig">Unspent</span>` : ""}${o.kind === "stake" ? ` <span class="sig"><span class="badge">Locked stake</span></span>` : ""}</span>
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
