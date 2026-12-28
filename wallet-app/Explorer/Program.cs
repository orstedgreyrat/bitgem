// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Bitgem Explorer: a block explorer in the manner of mempool.space. It reads everything from a Bitgem node on this
// computer and shows it as web pages. It only reads: it holds no keys and sends nothing to the network.

using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Bitgem.Explorer;
using Bitgem.Wallet;

const string Help = """
Bitgem Explorer

  bitgem-explorer [options]

  --network <n>       main (default), test or practice
  --node-data <dir>   the data folder of the Bitgem node to read (default: the one of Bitgem Wallet, on Linux of Bitgem Miner)
  --programs <dir>    where bitgemd is, if the explorer must start the node itself
  --listen <ip:port>  where the pages are served (default 127.0.0.1:44480 practice, 34480 test, 24480 main)
  --wallet-api        also serve phone wallets: their coins, and sending their signed payments (POST /api/wallet, /api/send)
  --help              this text

Open the address it prints in a web browser. Only this computer can open it, unless --listen names another address.
""";

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = System.Text.Encoding.UTF8;
var a = args.ToList();
string? Value(string name) { int i = a.IndexOf(name); if (i < 0) return null; if (i + 1 >= a.Count) throw new ArgumentException($"{name} needs a value"); var v = a[i + 1]; a.RemoveRange(i, 2); return v; }
if (a.Remove("--help") || a.Remove("-h")) { Console.WriteLine(Help); return 0; }
Network net;
IPEndPoint listen;
string data, programs;
string? siteFolder;
bool walletApi = false;
try
{
    net = (Value("--network") ?? Network.Default.Chain) switch { "practice" or "local" or "regtest" => Network.Local, "test" => Network.Test, "main" => Network.Main, var n => throw new ArgumentException($"Unknown network: {n}") };
    var home = Environment.GetFolderPath(OperatingSystem.IsWindows() ? Environment.SpecialFolder.LocalApplicationData : Environment.SpecialFolder.UserProfile);
    data = Path.GetFullPath(Value("--node-data") ?? Path.Combine(home, OperatingSystem.IsWindows() ? "Bitgem Wallet" : ".bitgem-miner", net.Practice ? "practice" : net.Chain, "node"));
    var exe = OperatingSystem.IsWindows() ? ".exe" : "";
    programs = Value("--programs") ?? new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "node") }.FirstOrDefault(d => File.Exists(Path.Combine(d, "bitgemd" + exe))) ?? AppContext.BaseDirectory;
    programs = Path.Combine(programs, "bitgemd" + exe);
    var port = net == Network.Main ? 24480 : net == Network.Test ? 34480 : 44480;
    listen = IPEndPoint.TryParse(Value("--listen") ?? $"127.0.0.1:{port}", out var l) ? l : throw new ArgumentException("--listen: an address such as 127.0.0.1:44480");
    // For working on the pages: read them from this folder instead of from the program.
    siteFolder = Value("--site");
    walletApi = a.Remove("--wallet-api");
    if (a.Count > 0) throw new ArgumentException($"Unknown option: {a[0]}");
}
catch (ArgumentException e) { Console.Error.WriteLine(e.Message); Console.Error.WriteLine("bitgem-explorer --help shows the options."); return 2; }

var node = new Node(programs, data, net) { Archive = true }; // an explorer shows old blocks too
if (!await node.JoinAsync())
{
    if (!File.Exists(programs)) { Console.Error.WriteLine($"No Bitgem node runs for {data}, and bitgemd is not in {Path.GetDirectoryName(programs)}. Start Bitgem Wallet or Miner, or use --programs."); return 1; }
    Console.WriteLine("Starting the Bitgem node…");
    await node.StartAsync(false);
}
var explorer = new Explorer(node, net) { KeepWaiting = walletApi };
explorer.Start();

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(listen));
var app = builder.Build();
Api.Map(app, explorer, siteFolder);
if (walletApi) WalletApi.Map(app, explorer);
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"Bitgem Explorer · {(net.Practice ? "practice network" : net.Chain + " network")} · open http://{listen}/ · stop with Ctrl+C"));
await app.RunAsync();
explorer.Dispose();
if (node.Own) await node.StopAsync();
node.Dispose();
return 0;

namespace Bitgem.Explorer
{
    public static class Api
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static void Map(WebApplication app, Explorer x, string? siteFolder = null)
        {
            var site = Assembly.GetExecutingAssembly();
            app.Use(async (c, next) =>
            {
                // Read only pages of public data. Nothing here may be framed or run scripts from elsewhere.
                c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self'; frame-ancestors 'none'";
                c.Response.Headers["X-Content-Type-Options"] = "nosniff";
                c.Response.Headers["Referrer-Policy"] = "no-referrer";
                // After an update the pages must come new, not from the browser's store.
                c.Response.Headers["Cache-Control"] = "no-cache";
                try { await next(); }
                catch (Exception e) when (!c.Response.HasStarted && e is not OperationCanceledException)
                {
                    // A page that cannot be made says why, instead of an empty error.
                    c.Response.StatusCode = 500;
                    await c.Response.WriteAsJsonAsync(new { error = "The explorer could not make this page: " + e.Message });
                }
            });
            app.MapGet("/", () => File("index.html"));
            app.MapGet("/{file}", (string file) => File(file));
            IResult File(string name)
            {
                var s = siteFolder is null ? site.GetManifestResourceStream("site/" + name)
                    : name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') && System.IO.File.Exists(Path.Combine(siteFolder, name)) ? System.IO.File.OpenRead(Path.Combine(siteFolder, name)) : null;
                if (s is null) return Results.NotFound();
                var type = Path.GetExtension(name) switch { ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", ".png" => "image/png", ".svg" => "image/svg+xml", _ => "application/octet-stream" };
                return Results.Stream(s, type);
            }

            app.MapGet("/api/summary", () => Ok(Summary(x)));
            app.MapGet("/api/blocks", (int? from) =>
            {
                var top = Math.Min(from ?? x.Index.Height, x.Index.Height);
                return Ok(Enumerable.Range(0, Math.Max(0, Math.Min(15, top + 1))).Select(i => x.Index.Block(top - i)).OfType<BlockInfo>().Select(b => BlockRow(x, b)));
            });
            app.MapGet("/api/validators", async () =>
            {
                try
                {
                    var info = await x.Node.CallAsync("getstakeinfo");
                    var list = await x.Node.CallAsync("listvalidators");
                    return Results.Json(new { stake = info, validators = list });
                }
                catch (RpcException e) { return Results.Json(new { error = "The node does not answer about validators: " + e.Message }, statusCode: 503); }
            });
            app.MapGet("/api/block/{id}", (string id, int? page) =>
            {
                var b = int.TryParse(id, out var h) ? x.Index.Block(h) : x.Index.Block(id.ToLowerInvariant());
                if (b is null) return Results.NotFound(new { error = "No block with this height or hash" });
                var txs = x.Index.TxsOf(b.Height);
                int p = Math.Max(0, page ?? 0);
                return Ok(new
                {
                    block = BlockRow(x, b),
                    previous = b.Previous,
                    next = x.Index.Block(b.Height + 1)?.Hash,
                    confirmations = x.Index.Height - b.Height + 1,
                    weight = b.Weight,
                    difficulty = b.Difficulty,
                    nonce = b.Nonce,
                    bits = b.Bits,
                    fees = b.Fees,
                    paid = b.Paid,
                    txCount = txs.Count,
                    page = p,
                    txs = txs.Skip(p * 25).Take(25).Select(t => Tx(x, t)),
                });
            });
            app.MapGet("/api/tx/{id}", async (string id) =>
            {
                id = id.ToLowerInvariant();
                var t = x.Index.Tx(id);
                if (t is null && id.Length == 64 && id.All(Uri.IsHexDigit))
                {
                    try { t = await WaitingTx(x, id); } catch (RpcException) { }
                }
                return t is null ? Results.NotFound(new { error = "No transaction with this id, in the chain or the mempool" }) : Ok(Tx(x, t));
            });
            app.MapGet("/api/address/{address}", (string address) =>
            {
                address = address.Trim().ToLowerInvariant();
                var info = x.Index.Address(address);
                // The address of a locked bond or stake cannot be paid, but it is on the chain.
                if (info is null) try { Bech32m.Read(address, x.Net); } catch (WalletException e) { return Results.BadRequest(new { error = e.Message }); }
                return Ok(new
                {
                    address,
                    received = info?.Received ?? 0,
                    sent = info?.Sent ?? 0,
                    balance = (info?.Received ?? 0) - (info?.Sent ?? 0),
                    txCount = info?.Txs.Count ?? 0,
                    txs = (info?.Txs ?? []).Take(50).Select(t => Tx(x, t)),
                });
            });
            // When each block of the first 31 days came, in seconds after block 0.
            app.MapGet("/api/start", () =>
            {
                long birth = x.Index.Block(0)?.Time ?? 0;
                var after = new List<long>();
                for (int h = 0; x.Index.Block(h) is { } b && b.Time - birth <= 31 * 86400; h++) after.Add(b.Time - birth);
                return Ok(new { birth, after });
            });
            app.MapGet("/api/holders", () =>
            {
                var all = x.Index.Holders();
                return Ok(new
                {
                    height = x.Index.Height,
                    count = all.Count,
                    total = all.Sum(h => h.Balance),
                    staked = all.Where(h => h.Kind == "stake").Sum(h => h.Balance),
                    bonds = all.Where(h => h.Kind == "bond").Sum(h => h.Balance),
                    top10 = all.Take(10).Sum(h => h.Balance),
                    list = all.Take(100).Select(h => new { address = h.Address, balance = h.Balance, kind = h.Kind, txs = h.Txs }),
                });
            });
            app.MapGet("/api/account/{account}", async (string account) =>
            {
                account = account.Trim().ToLowerInvariant();
                if (!IsAccount(account)) return Results.BadRequest(new { error = "An account is 0x and 40 letters 0-9 and a-f" });
                try
                {
                    var a = await x.Node.CallAsync("getaccount", account);
                    var calls = new List<object>();
                    foreach (var t in (x.Index.Address(account)?.Txs ?? []).Take(25)) calls.Add(new { id = t.Id, height = t.Height, time = t.Time, receipt = await ReceiptAsync(x, t.Id) });
                    return Ok(new
                    {
                        account,
                        exists = a.GetProperty("exists").GetBoolean(),
                        closed = a.TryGetProperty("closed", out var cl) && cl.GetBoolean(),
                        balance = ChainIndex.Ors(a.GetProperty("balance")),
                        nonce = a.GetProperty("nonce").GetInt64(),
                        codeSize = a.GetProperty("codesize").GetInt32(),
                        stateRoot = a.GetProperty("stateroot").GetString(),
                        block = a.GetProperty("block").GetString(),
                        token = a.GetProperty("codesize").GetInt32() > 0 ? await TokenAsync(x, account) : null,
                        callCount = x.Index.Address(account)?.Txs.Count ?? 0,
                        calls,
                    });
                }
                catch (RpcException e) { return Results.BadRequest(new { error = e.Message }); }
            });
            app.MapGet("/api/call/{id}", async (string id) =>
            {
                id = id.Trim().ToLowerInvariant();
                if (id.Length != 64 || !id.All(Uri.IsHexDigit)) return Results.BadRequest(new { error = "Not a transaction id" });
                return await ReceiptAsync(x, id) is { } r ? Ok(r) : Results.NotFound(new { error = "No contract call of this transaction in the chain" });
            });
            app.MapGet("/api/search", (string q) =>
            {
                q = (q ?? "").Trim().ToLowerInvariant();
                if (q.Length == 0) return Results.NotFound(new { error = "Type a block height, a block or transaction id, or an address" });
                if (int.TryParse(q.Replace(",", ""), out var h) && x.Index.Block(h) is not null) return Ok(new { kind = "block", id = h.ToString() });
                if (q.Length == 64 && q.All(Uri.IsHexDigit))
                {
                    if (x.Index.Block(q) is { } b) return Ok(new { kind = "block", id = b.Height.ToString() });
                    return Ok(new { kind = "tx", id = q });
                }
                if (q.StartsWith(x.Net.Hrp + "1") || Bech32m.IsVault(q, x.Net)) return Ok(new { kind = "address", id = q });
                if (IsAccount(q)) return Ok(new { kind = "account", id = q });
                return Results.NotFound(new { error = "Nothing found. Type a block height, a block or transaction id, a GEM address or a 0x account" });
            });
        }

        private static IResult Ok(object o) => Results.Json(o, Json);

        private static bool IsAccount(string s) => s.Length == 42 && s.StartsWith("0x") && s[2..].All(Uri.IsHexDigit);

        /// <summary>Name, symbol and decimals of an BIT-44 token (the ERC-20 form), read with calls that change nothing.</summary>
        private static async Task<object?> TokenAsync(Explorer x, string contract)
        {
            // The selectors of name(), symbol(), decimals(), totalSupply() and contractURI(), written out: the explorer has no Keccak.
            async Task<byte[]?> View(string selector)
            {
                var r = await x.Node.CallAsync("callcontract", contract, selector, "0x0000000000000000000000000000000000000000", "0", 1_000_000);
                return r.GetProperty("valid").GetBoolean() && r.GetProperty("status").GetString() == "success" ? Convert.FromHexString(r.GetProperty("output").GetString()!) : null;
            }
            try
            {
                var symbol = Abi.String(await View("95d89b41"));
                var decimals = Abi.Uint(await View("313ce567"));
                if (symbol is null || decimals is null || decimals > 36) return null;
                var supply = Abi.Uint(await View("18160ddd"));
                return new { name = Abi.String(await View("06fdde03")) ?? symbol, symbol, decimals = (int)decimals, supply = supply?.ToString(), link = Abi.String(await View("e8a3d485")) };
            }
            catch (RpcException) { return null; }
        }

        private static readonly Dictionary<string, object?> Tokens = [];

        /// <summary>What a call did, from the node's receipt, with token transfers in words.</summary>
        private static async Task<object?> ReceiptAsync(Explorer x, string id)
        {
            JsonElement r;
            try { r = await x.Node.CallAsync("getcallreceipt", id); } catch (RpcException) { return null; }
            var logs = new List<object>();
            foreach (var l in r.GetProperty("logs").EnumerateArray())
            {
                var contract = l.GetProperty("address").GetString()!;
                var topics = l.GetProperty("topics").EnumerateArray().Select(t => t.GetString()!).ToArray();
                var data = l.GetProperty("data").GetString()!;
                object? transfer = null;
                if (topics.Length == 3 && topics[0] == Abi.TransferTopic && data.Length == 64)
                {
                    object? token;
                    lock (Tokens) Tokens.TryGetValue(contract, out token);
                    if (token is null) { token = await TokenAsync(x, contract); lock (Tokens) Tokens[contract] = token; }
                    transfer = new { from = "0x" + topics[1][24..], to = "0x" + topics[2][24..], amount = System.Numerics.BigInteger.Parse("0" + data, System.Globalization.NumberStyles.HexNumber).ToString(), token };
                }
                logs.Add(new { contract, topics, data, transfer });
            }
            return new
            {
                block = r.GetProperty("block").GetString(),
                height = r.GetProperty("height").GetInt32(),
                from = r.GetProperty("from").GetString(),
                to = r.GetProperty("to").GetString(),
                gemIn = ChainIndex.Ors(r.GetProperty("gemin")),
                value = ChainIndex.Ors(r.GetProperty("value")),
                status = r.GetProperty("status").GetString(),
                gasUsed = r.GetProperty("gasused").GetInt64(),
                gasRefund = ChainIndex.Ors(r.GetProperty("gasrefund")),
                deposit = ChainIndex.Ors(r.GetProperty("deposit")),
                created = r.TryGetProperty("created", out var c) ? c.GetString() : null,
                logs,
                withdrawals = r.GetProperty("withdrawals").EnumerateArray().Select(w => new { version = w.GetProperty("version").GetInt32(), program = w.GetProperty("program").GetString(), amount = ChainIndex.Ors(w.GetProperty("amount")) }).ToList(),
            };
        }

        private static async Task<TxInfo?> WaitingTx(Explorer x, string id)
        {
            var raw = await x.Node.CallAsync("getrawtransaction", id, true);
            var t = x.Index.Read(raw);
            // Inputs that spend other waiting payments: their values come from the node.
            var ins = new List<TxIn>();
            foreach (var i in t.Ins)
            {
                if (i.PrevTx is null || i.Address is not null) { ins.Add(i); continue; }
                var p = await x.Node.CallAsync("getrawtransaction", i.PrevTx, true);
                var o = p.GetProperty("vout")[i.PrevN];
                var s = o.GetProperty("scriptPubKey");
                ins.Add(i with { Address = s.TryGetProperty("address", out var ad) ? ad.GetString() : null, Value = ChainIndex.Ors(o.GetProperty("value")) });
            }
            var w = x.Mempool.FirstOrDefault(m => m.Id == id);
            return new TxInfo { Id = t.Id, Ins = ins, Outs = t.Outs, Coinbase = t.Coinbase, Stake = t.Stake, Fee = t.Stake ? 0 : w?.Fee ?? Math.Max(0, ins.Sum(i => i.Value) - t.Outs.Sum(o => o.Value)), VSize = t.VSize, Size = t.Size, Height = -1, Time = w?.Time ?? 0 };
        }

        private static object BlockRow(Explorer x, BlockInfo b) => BlockRow(b, x.PoolOf(b));
        private static object BlockRow(BlockInfo b, (string Id, string Name)? validator) => new
        {
            height = b.Height,
            hash = b.Hash,
            time = b.Time,
            txs = b.Txs,
            size = b.Size,
            fees = b.Fees,
            reward = b.Reward,
            medianRate = b.MedianRate,
            minRate = b.MinRate,
            maxRate = b.MaxRate,
            pool = b.Pool,
            // The fee of a validator's pool is no member.
            members = b.Paid.Take(b.Paid.Count - (validator is null ? 0 : 1)).Select(p => p.Address).Distinct().Count(),
            validator = validator is { } v ? new { id = v.Id, name = PoolLook.NameOr(v.Name, v.Id) } : null,
            miner = b.Paid.Count == 1 ? b.Paid[0].Address : null,
        };

        private static object Tx(Explorer x, TxInfo t) => new
        {
            id = t.Id,
            height = t.Height,
            confirmations = t.Height < 0 ? 0 : x.Index.Height - t.Height + 1,
            time = t.Time,
            coinbase = t.Coinbase,
            settlement = t.Settlement,
            stake = t.Stake,
            fee = t.Fee,
            vsize = t.VSize,
            size = t.Size,
            rate = t.Rate,
            value = t.Outs.Sum(o => o.Value),
            ins = t.Ins.Select(i => new { prevTx = i.PrevTx, prevN = i.PrevN, address = i.Address, value = i.Value, signature = i.Signature, witnessBytes = i.WitnessBytes }),
            outs = t.Outs.Select(o => new { address = o.Address, value = o.Value, kind = o.Kind, spentBy = o.SpentBy }),
        };

        private static List<object> NextBlock(Explorer x, List<Waiting> mempool)
        {
            var list = new List<object>();
            long size = 0;
            foreach (var m in mempool.OrderByDescending(m => m.PackageRate))
            {
                if (size + m.VSize > x.BlockVSize || list.Count >= 2000) break;
                size += m.VSize;
                list.Add(new { id = m.Id, v = m.VSize, r = Math.Round(m.Rate, 2) });
            }
            return list;
        }

        private static object Summary(Explorer x)
        {
            var (none, low, medium, high) = x.Fees();
            var (seconds, change, count) = x.Pace();
            var tip = x.Index.Block(x.Index.Height);
            var mempool = x.Mempool;
            var recent = mempool.OrderByDescending(m => m.Time).Take(6).Select(m => new { id = m.Id, fee = m.Fee, rate = m.Rate, vsize = m.VSize, waiting = true, value = x.ValueOf(m.Id) }).ToList();
            if (recent.Count < 6 && tip is not null)
                recent.AddRange(Enumerable.Range(0, Math.Min(20, x.Index.Height + 1)).SelectMany(i => x.Index.TxsOf(x.Index.Height - i).Where(t => !t.Coinbase)).Take(6 - recent.Count)
                    .Select(t => new { id = t.Id, fee = t.Fee, rate = t.Rate, vsize = t.VSize, waiting = false, value = (long?)t.Outs.Sum(o => o.Value) }));
            return new
            {
                network = x.Net.Practice ? "practice" : x.Net.Chain,
                hrp = x.Net.Hrp,
                connected = x.Connected,
                problem = x.Problem,
                height = x.Index.Height,
                speed = x.NetworkSpeed,
                difficulty = tip?.Difficulty ?? 0,
                tipTime = tip?.Time ?? 0,
                blockSeconds = x.BlockSeconds,
                pace = new { seconds, change, blocks = count },
                reward = tip?.Reward - tip?.Fees ?? 0,
                fees = new { none, low, medium, high },
                // A payment from one coin to an address, with change: what most payments are.
                typicalVSize = Transaction.VirtualSize(1, 2),
                blockVSize = x.BlockVSize,
                mempool = new { count = mempool.Count, vsize = mempool.Sum(m => (long)m.VSize), usage = x.MempoolBytes, limit = x.MempoolLimit, minimum = x.MinimumRate },
                upcoming = x.Upcoming.Take(4),
                blocks = x.Index.Newest(8).Select(b => BlockRow(x, b)),
                // For the picture of the next block: the transactions in it, by size and fee.
                next = NextBlock(x, mempool),
                // The last two hours, a point for every half minute.
                history = x.History.Skip(1).GroupBy(h => h.Time / 30).Select(g => new { t = g.Key * 30, n = g.Last().Count, i = Math.Round(g.Average(h => h.Incoming), 2), v = Math.Round(g.Average(h => h.IncomingVSize), 1) }),
                recent,
            };
        }
    }
}
