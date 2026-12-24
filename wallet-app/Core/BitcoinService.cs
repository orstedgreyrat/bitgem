// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bitgem.Wallet;

/// <summary>What a wallet knows about its Bitcoin. Balances are always counted from these transactions.</summary>
public sealed class BtcInfo
{
    public uint NextReceive { get; set; }
    public uint NextChange { get; set; }
    /// <summary>When all addresses were looked at the last time, not only the ones in use.</summary>
    public DateTimeOffset Scanned { get; set; }
    public long Tip { get; set; }
    public List<BtcTx> Txs { get; set; } = [];
    /// <summary>For each address how many payments the server had: "in blocks/waiting".</summary>
    public Dictionary<string, string> Marks { get; set; } = [];
    /// <summary>Own payments that were sped up: the server may still list them for a while, but they will not happen unless one gets into a block.</summary>
    public List<string> Replaced { get; set; } = [];
}

public sealed class BtcTx
{
    public string Id { get; set; } = "";
    /// <summary>The block, or 0 while it waits for one.</summary>
    public long Height { get; set; }
    public DateTimeOffset Time { get; set; }
    public long Fee { get; set; }
    /// <summary>Newly mined coins. They can be used after 100 blocks.</summary>
    public bool Mined { get; set; }
    /// <summary>Coins of this wallet that it spends, and those that it makes.</summary>
    public List<BtcCoin> In { get; set; } = [];
    public List<BtcCoin> Out { get; set; } = [];
    /// <summary>What went to others, and one of their addresses. For income the address of the sender.</summary>
    public long ToOthers { get; set; }
    public string Other { get; set; } = "";
    /// <summary>Another payment used its coins, so it can never happen.</summary>
    public bool Failed { get; set; }
    /// <summary>The signed payment, to offer it again when the network lost it. Empty once it is in a block.</summary>
    public string Raw { get; set; } = "";
    [JsonIgnore] public DateTime Offered { get; set; }
    [JsonIgnore] public bool Outgoing => In.Count > 0;
    [JsonIgnore] public long Value => Outgoing ? ToOthers : Out.Sum(c => c.Value);
}

/// <summary>Fees in satoshi per virtual byte: about an hour (6 blocks), about 30 minutes (3 blocks), the next block.</summary>
public sealed record BtcRates(double Slow, double Normal, double Fast);

/// <summary>A payment that is ready to sign.</summary>
public sealed record BtcPayment(string Address, long Value, long Fee, IReadOnlyList<BtcCoin> Inputs, IReadOnlyList<BtcOutput> Outputs, string Change, long ChangeValue);

/// <summary>Balances and payments on Bitcoin, through a public server with the Esplora interface. The server sees addresses, never a key.
/// Everything runs on the thread that calls, which must have a queue of its own like the thread of a window.</summary>
public sealed class BitcoinService(Vault vault, Func<string?> server, HttpClient http, params string[] standard)
{
    /// <summary>Unused addresses in a row after which a wallet ends, as in BIP 44.</summary>
    public const int Gap = 20;
    private const int MaxInputs = 200, MaxHistory = 2000;
    private const long MinPayment = 546;
    /// <summary>The highest fee that the wallet takes, in sat/vB.</summary>
    public const long MaxRate = 500;
    public static readonly BtcNetwork Net = BtcNetwork.Current;
    private readonly SemaphoreSlim _sending = new(1), _requests = new(4);
    private string _checked = "";
    private int _count;
    private (DateTime Time, BtcRates Rates) _rates;
    /// <summary>The lowest fee that the wallet uses, in sat/vB. Most nodes refuse less.</summary>
    public const double MinRate = 1;

    // ---------------------------------------------------------------- the server

    private readonly string[] _standard = standard.Length > 0 ? standard : [Net.Server, Net.Backup];
    private int _which;
    /// <summary>The server that is asked when the person has not chosen one.</summary>
    public string Standard => _standard[_which];
    private string Url => (server() ?? Standard).TrimEnd('/');

    private async Task<string> GetAsync(string path, CancellationToken stop)
    {
        var url = Url;
        if (_checked != url)
        {
            try { await CheckServerAsync(url, stop); }
            catch (HttpRequestException) when (server() is null)
            {
                // Only a standard server is ever replaced, never one that the person chose.
                _which = (_which + 1) % _standard.Length;
                url = Url;
                await CheckServerAsync(url, stop);
            }
            _checked = url;
        }
        try { return await SendAsync(url + path, null, stop); }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError) { _checked = ""; throw; }
    }

    private async Task<string> SendAsync(string url, string? body, CancellationToken stop)
    {
        // A question is asked up to 3 times when the connection broke: a new connection goes to another computer of the server.
        for (int left = body is null ? 2 : 0; ; left--)
            try { return await SendOnceAsync(url, body, stop); }
            catch (HttpRequestException e) when (left > 0 && e.HttpRequestError is HttpRequestError.SecureConnectionError or HttpRequestError.ConnectionError) { }
    }

    private async Task<string> SendOnceAsync(string url, string? body, CancellationToken stop)
    {
        await _requests.WaitAsync(stop);
        try
        {
            _count++;
            using var r = body is null ? await http.GetAsync(url, stop) : await http.PostAsync(url, new StringContent(body, Encoding.ASCII, "text/plain"), stop);
            var text = await r.Content.ReadAsStringAsync(stop);
            if (r.IsSuccessStatusCode) return text;
            if (body is not null && r.StatusCode == HttpStatusCode.BadRequest && text.Contains("RPC error", StringComparison.OrdinalIgnoreCase)) throw new RpcException(-26, EvmService.Clean(text, 200));
            throw new HttpRequestException(r.StatusCode == HttpStatusCode.TooManyRequests ? "The server has too much to do. The app tries again later." : "The server does not answer.");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new HttpRequestException("The server does not answer."); }
        finally { _requests.Release(); }
    }

    /// <summary>Makes sure that an address is a server of this network. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public async Task CheckServerAsync(string url, CancellationToken stop = default)
    {
        EvmService.CheckUrl(url);
        var first = (await SendAsync(url.TrimEnd('/') + "/block-height/0", null, stop)).Trim();
        if (first == Net.Genesis) return;
        if (first.Length != 64 || !first.All(char.IsAsciiHexDigit)) throw new HttpRequestException("The server gave an answer that makes no sense.");
        throw new WalletException($"This server belongs to another network. The wallet needs one of Bitcoin{(Net.TestName.Length > 0 ? " " + Net.TestName : "")}.");
    }

    // ---------------------------------------------------------------- addresses

    /// <summary>Make the addresses of a wallet. Quick, and works without a connection.</summary>
    public void Open(OpenWallet w)
    {
        if (!w.Info.HasBtc) return;
        Derive(w);
        Count(w);
    }

    private void Derive(OpenWallet w)
    {
        int[] need = w.Info.SingleKey ? [1, 0] : [(int)w.Info.Btc.NextReceive + Gap, (int)w.Info.Btc.NextChange + Gap];
        if (w.BtcAddresses[0].Count >= need[0] && w.BtcAddresses[1].Count >= need[1]) return;
        using var keys = vault.Keys(w.Info);
        for (uint chain = 0; chain < 2; chain++)
            for (var i = (uint)w.BtcAddresses[chain].Count; i < need[chain]; i++)
            {
                var key = keys.BtcKey(chain, i, Net);
                string a;
                try { a = BtcAddress.FromKey(key, Net); }
                finally { CryptographicOperations.ZeroMemory(key); }
                w.BtcAddresses[chain].Add(a);
                w.BtcOwn[a] = (chain, i);
            }
    }

    private static HashSet<string> Used(OpenWallet w) => [.. w.Info.Btc.Txs.SelectMany(t => t.In.Concat(t.Out)).Select(c => c.Address)];

    /// <summary>A new receiving address. The old ones keep working.</summary>
    public void NextAddress(OpenWallet w)
    {
        if (w.Info.SingleKey) throw new WalletException("A wallet made from a private key always uses the same address.");
        var last = Used(w).Where(a => w.BtcOwn[a].Chain == 0).Select(a => (int)w.BtcOwn[a].Index).DefaultIfEmpty(-1).Max();
        // Other wallets stop looking after 20 unused addresses in a row. Payments behind that would be hard to find with the words.
        if (w.Info.Btc.NextReceive - last >= Gap - 1) throw new WalletException($"There are already {Gap - 1} new addresses without a payment. Use one of them first.");
        w.Info.Btc.NextReceive++;
        Derive(w);
        vault.Save();
    }

    /// <summary>The addresses that matter to a person: those with coins first, then the one that is shown now, then the used ones.</summary>
    public static IReadOnlyList<AddressCoins> AddressesOf(OpenWallet w)
    {
        var values = Unspent(w.Info.Btc).GroupBy(c => c.Coin.Address).ToDictionary(g => g.Key, g => g.Sum(c => c.Coin.Value));
        var used = Used(w);
        return [.. values.OrderByDescending(v => v.Value).Select(v => v.Key).Append(w.BtcReceiveAddress).Concat(used.OrderBy(a => w.BtcOwn[a])).Distinct().Select(a => new AddressCoins(a, values.GetValueOrDefault(a), used.Contains(a)))];
    }

    public string PrivateKeyOf(OpenWallet w, string address)
    {
        var (chain, index) = w.BtcOwn[address];
        using var keys = vault.Keys(w.Info);
        var key = keys.BtcKey(chain, index, Net);
        try { return BtcPrivateKey.Format(key, Net); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // ---------------------------------------------------------------- balances and activity

    private static List<(BtcCoin Coin, bool Ready)> Unspent(BtcInfo b)
    {
        var spent = b.Txs.Where(t => !t.Failed).SelectMany(t => t.In).Select(c => (c.TxId, c.Vout)).ToHashSet();
        return [.. b.Txs.Where(t => !t.Failed).SelectMany(t => t.Out.Where(c => !spent.Contains((c.TxId, c.Vout)))
            // Own change can be used at once. Income must be in a block first, or its sender could still take it back.
            .Select(c => (c, t.Height > 0 ? !t.Mined || b.Tip - t.Height + 1 >= 100 : t.Outgoing)))];
    }

    private static void Count(OpenWallet w)
    {
        if (w.Info.Btc.Tip == 0) return; // never asked
        var coins = Unspent(w.Info.Btc);
        w.Coins[BtcNetwork.Id] = coins.Where(c => c.Ready).Sum(c => c.Coin.Value);
        w.BtcPending = coins.Where(c => !c.Ready).Sum(c => c.Coin.Value);
    }

    /// <summary>Read what is new. Public servers allow few questions, so nothing happens when the last time was a moment ago.</summary>
    public async Task RefreshAsync(OpenWallet w, CancellationToken stop)
    {
        if (!w.Info.HasBtc || DateTime.UtcNow < w.BtcAgain) return;
        w.BtcAgain = DateTime.MaxValue; // one at a time
        var before = _count;
        try
        {
            await ReadAsync(w, stop);
            w.NetProblems.Remove(BtcNetwork.Id);
            w.Online.Add(BtcNetwork.Id);
        }
        catch (Exception e) when (e is HttpRequestException or WalletException or RpcException) { w.NetProblems[BtcNetwork.Id] = e.Message; w.Online.Remove(BtcNetwork.Id); }
        finally { w.BtcAgain = DateTime.UtcNow.AddSeconds(new Uri(Url).IsLoopback ? 1 : Math.Max(20, 6 * (_count - before))); }
    }

    private sealed record Found(string Address, string Mark, List<JsonElement>? Txs);

    private async Task ReadAsync(OpenWallet w, CancellationToken stop)
    {
        var b = w.Info.Btc;
        if (!long.TryParse(await GetAsync("/blocks/tip/height", stop), NumberStyles.None, CultureInfo.InvariantCulture, out var tip)) throw new HttpRequestException("The server gave an answer that makes no sense.");
        var found = new List<Found>();
        var now = DateTimeOffset.UtcNow;
        var all = b.Scanned == default ? w.Info.Restored : now - b.Scanned > TimeSpan.FromDays(1);
        if (all && !w.Info.SingleKey)
        {
            for (uint chain = 0; chain < 2; chain++)
            {
                // Until enough addresses in a row were never used.
                for (int i = 0, end = Gap; i < end;)
                {
                    var part = new List<string>();
                    for (; i < end; i++) part.Add(AddressAt(w, chain, (uint)i));
                    var got = await Task.WhenAll(part.Select(a => LookAsync(w, a, stop)));
                    found.AddRange(got);
                    var last = Array.FindLastIndex(got, f => f.Mark != "0/0");
                    if (last >= 0) end = i - part.Count + last + 1 + Gap;
                    else if (i < (chain == 0 ? b.NextReceive : b.NextChange)) end = i + Gap;
                }
            }
        }
        else
        {
            var watch = Unspent(b).Select(c => c.Coin.Address).Concat(b.Txs.Where(t => t.Height == 0 && !t.Failed).SelectMany(t => t.In.Concat(t.Out)).Select(c => c.Address)).ToHashSet();
            var used = Used(w);
            for (var i = (int)(w.Info.SingleKey ? 0 : b.NextReceive); i >= 0 && w.BtcAddresses[0][i] is var a; i--)
            {
                if (i != b.NextReceive && used.Contains(a) && !w.Info.SingleKey) break;
                watch.Add(a);
            }
            // Somebody can still pay to an old empty address. A few of them each time, so that all get their turn.
            var old = used.Except(watch).OrderBy(a => w.BtcOwn[a]).ToList();
            for (int i = 0; i < Math.Min(4, old.Count); i++) watch.Add(old[w.BtcTurn++ % old.Count]);
            found.AddRange(await Task.WhenAll(watch.Select(a => LookAsync(w, a, stop))));
        }
        stop.ThrowIfCancellationRequested();

        // Everything is read. From here on nothing waits, so nothing can come in between.
        var before = JsonSerializer.Serialize(b);
        b.Tip = Math.Max(b.Tip, tip);
        if (all || b.Scanned == default) b.Scanned = now;
        Learn(w, found, tip);
        var offer = Settle(b, found);
        Count(w);
        if (JsonSerializer.Serialize(b) != before) vault.Save();

        foreach (var t in offer)
        {
            t.Offered = DateTime.UtcNow;
            try { await SendAsync(Url + "/tx", t.Raw, stop); } catch (RpcException) { }
        }
    }

    private string AddressAt(OpenWallet w, uint chain, uint index)
    {
        if (index >= w.BtcAddresses[chain].Count)
        {
            // Only while looking for old coins. What is not used after all does no harm.
            using var keys = vault.Keys(w.Info);
            for (var i = (uint)w.BtcAddresses[chain].Count; i <= index; i++)
            {
                var key = keys.BtcKey(chain, i, Net);
                var a = BtcAddress.FromKey(key, Net);
                CryptographicOperations.ZeroMemory(key);
                w.BtcAddresses[chain].Add(a);
                w.BtcOwn[a] = (chain, i);
            }
        }
        return w.BtcAddresses[chain][(int)index];
    }

    /// <summary>One small question for an address. Its payments are only read when their number changed or one is waiting.</summary>
    private async Task<Found> LookAsync(OpenWallet w, string address, CancellationToken stop)
    {
        var b = w.Info.Btc;
        try
        {
            using var doc = JsonDocument.Parse(await GetAsync($"/address/{address}", stop));
            int Txs(string part) => doc.RootElement.GetProperty(part).GetProperty("tx_count").GetInt32();
            var (blocks, waiting) = (Txs("chain_stats"), Txs("mempool_stats"));
            var mark = $"{blocks}/{waiting}";
            var old = b.Marks.GetValueOrDefault(address, "0/0");
            if (mark == old && !b.Txs.Any(t => t.Height == 0 && !t.Failed && t.In.Concat(t.Out).Any(c => c.Address == address))) return new(address, mark, null);
            var fresh = blocks - int.Parse(old[..old.IndexOf('/')], CultureInfo.InvariantCulture);
            if (fresh > MaxHistory) throw new WalletException("An address has too many payments for a public server.");
            var list = new List<JsonElement>();
            var last = "";
            for (int inBlocks = 0; ;)
            {
                using var page = JsonDocument.Parse(await GetAsync($"/address/{address}/txs{(last.Length > 0 ? "/chain/" + last : "")}", stop));
                var txs = page.RootElement.EnumerateArray().Select(t => t.Clone()).ToList();
                list.AddRange(txs);
                var confirmed = txs.Where(t => t.GetProperty("status").GetProperty("confirmed").GetBoolean()).ToList();
                inBlocks += confirmed.Count;
                if (inBlocks >= fresh || confirmed.Count == 0) break;
                last = Id(confirmed[^1]);
            }
            return new(address, mark, list);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { throw new HttpRequestException("The server gave an answer that makes no sense."); }
    }

    private static string Id(JsonElement tx) => tx.GetProperty("txid").GetString() is { Length: 64 } s && s.All(char.IsAsciiHexDigitLower) ? s : throw new FormatException();

    private void Learn(OpenWallet w, List<Found> found, long tip = long.MaxValue)
    {
        var b = w.Info.Btc;
        List<BtcTx> fresh;
        try { fresh = [.. found.Where(f => f.Txs is not null).SelectMany(f => f.Txs!).DistinctBy(Id).Select(t => Read(w, t))]; }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { throw new HttpRequestException("The server gave an answer that makes no sense."); }
        foreach (var t in fresh)
        {
            if (b.Replaced.Contains(t.Id))
            {
                if (t.Height == 0) continue; // still listed, but sped up
                b.Replaced.Remove(t.Id); // the first one got into a block after all, so the faster one can never happen
            }
            var i = b.Txs.FindIndex(o => o.Id == t.Id);
            if (i < 0) { b.Txs.Add(t); continue; }
            var old = b.Txs[i];
            // mempool.space has several computers, and one can be a block behind for a moment.
            // A payment that was in a block stays there, unless the server is 6 blocks further and still says it waits.
            if (t.Height == 0 && old.Height > 0 && tip < old.Height + 6) continue;
            if (t.Height == 0) (t.Time, t.Raw, t.Offered) = (old.Time, old.Raw, old.Offered);
            b.Txs[i] = t;
        }
        foreach (var f in found) if (f.Mark == "0/0") b.Marks.Remove(f.Address); else b.Marks[f.Address] = f.Mark;
        foreach (var a in Used(w))
        {
            var (chain, index) = w.BtcOwn[a];
            if (w.Info.SingleKey) break;
            if (chain == 0) b.NextReceive = Math.Max(b.NextReceive, index + 1); else b.NextChange = Math.Max(b.NextChange, index + 1);
        }
        Derive(w);
    }

    private static BtcTx Read(OpenWallet w, JsonElement t)
    {
        static long Value(JsonElement o) => o.GetProperty("value").GetInt64() is >= 0 and <= 21_000_000L * 100_000_000 and var v ? v : throw new FormatException();
        static string Address(JsonElement o) => o.TryGetProperty("scriptpubkey_address", out var a) ? EvmService.Clean(a.GetString() ?? "", 100) : "";
        var id = Id(t);
        var status = t.GetProperty("status");
        var done = status.GetProperty("confirmed").GetBoolean();
        var r = new BtcTx { Id = id, Height = done ? status.GetProperty("block_height").GetInt64() : 0, Time = done ? DateTimeOffset.FromUnixTimeSeconds(status.GetProperty("block_time").GetInt64()) : DateTimeOffset.UtcNow, Fee = t.GetProperty("fee").GetInt64() };
        var sender = "";
        foreach (var i in t.GetProperty("vin").EnumerateArray())
        {
            if (i.GetProperty("is_coinbase").GetBoolean()) { r.Mined = true; continue; }
            var p = i.GetProperty("prevout");
            if (p.ValueKind != JsonValueKind.Object) continue;
            var a = Address(p);
            if (w.BtcOwn.ContainsKey(a)) r.In.Add(new(Id(i), i.GetProperty("vout").GetUInt32(), Value(p), a));
            else if (sender.Length == 0) sender = a;
        }
        uint n = 0;
        foreach (var o in t.GetProperty("vout").EnumerateArray())
        {
            var a = Address(o);
            if (w.BtcOwn.ContainsKey(a)) r.Out.Add(new(id, n, Value(o), a));
            else
            {
                r.ToOthers += Value(o);
                if (r.Outgoing && r.Other.Length == 0) r.Other = a;
            }
            n++;
        }
        if (!r.Outgoing) (r.Other, r.ToOthers) = (sender, 0);
        return r;
    }

    /// <summary>What happened to payments that wait. Returns those that must be offered again.</summary>
    private static List<BtcTx> Settle(BtcInfo b, List<Found> found)
    {
        var offer = new List<BtcTx>();
        var lists = found.Where(f => f.Txs is not null).ToDictionary(f => f.Address, f => f.Txs!.Select(Id).ToHashSet());
        for (var again = true; again;)
        {
            again = false;
            foreach (var t in b.Txs.Where(t => t.Height == 0 && !t.Failed).ToList())
            {
                var lost = t.In.Any(c => b.Txs.Any(o => o != t && (o.Height > 0 && o.In.Any(x => x.TxId == c.TxId && x.Vout == c.Vout) || o.Failed && o.Id == c.TxId)));
                if (!lost) continue;
                (t.Failed, t.Raw, again) = (true, "", true);
            }
        }
        foreach (var t in b.Txs.Where(t => t.Height == 0 && !t.Failed).ToList())
        {
            var asked = t.In.Concat(t.Out).Where(c => lists.ContainsKey(c.Address)).Select(c => lists[c.Address]).ToList();
            if (asked.Count == 0 || asked.Any(l => l.Contains(t.Id))) continue;
            if (t.Raw.Length == 0) b.Txs.Remove(t); // the network dropped it, and it is not ours to send again
            else if (DateTimeOffset.UtcNow - t.Time > TimeSpan.FromSeconds(60) && DateTime.UtcNow - t.Offered > TimeSpan.FromMinutes(2)) offer.Add(t);
        }
        return offer;
    }

    // ---------------------------------------------------------------- payments

    /// <summary>What payments pay now, from the server's estimates. Never lower than <see cref="MinRate"/>, and Fast is never lower than Normal.</summary>
    public async Task<BtcRates> RatesAsync()
    {
        if (DateTime.UtcNow - _rates.Time < TimeSpan.FromMinutes(1)) return _rates.Rates;
        double fast, normal, slow;
        try
        {
            using var doc = JsonDocument.Parse(await GetAsync("/fee-estimates", default));
            double? At(params string[] blocks) { foreach (var n in blocks) if (doc.RootElement.TryGetProperty(n, out var r)) return r.GetDouble(); return null; }
            normal = At("3", "2", "4") ?? MinRate;
            fast = At("1", "2") ?? normal;
            slow = At("6", "5", "4") ?? normal;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new HttpRequestException("The server gave an answer that makes no sense."); }
        if (fast > MaxRate || normal > MaxRate) throw new WalletException("The fee is not believable. The server may be broken.");
        static double Round(double r) => Math.Ceiling(Math.Max(MinRate, r) * 10) / 10;
        var rates = new BtcRates(Round(Math.Min(slow, normal)), Round(normal), Round(Math.Max(fast, normal)));
        _rates = (DateTime.UtcNow, rates);
        return rates;
    }

    /// <summary>Checks a fee that the person typed.</summary>
    public static double CheckRate(double rate) => rate < MinRate ? throw new WalletException($"The fee must be at least {MinRate} sat/vB.") : rate > MaxRate ? throw new WalletException($"The fee can be at most {MaxRate} sat/vB.") : rate;

    /// <summary>Choose coins and the fee. A null value sends everything. Without a rate the Normal fee is used.</summary>
    public async Task<BtcPayment> PlanAsync(OpenWallet w, string address, long? value, double? chosen = null)
    {
        var (to, script) = BtcAddress.Parse(address, Net);
        if (w.BtcOwn.ContainsKey(to)) throw new WalletException("This is an address of this same wallet.");
        if (w.Info.Btc.Tip == 0) throw new WalletException(w.NetProblems.GetValueOrDefault(BtcNetwork.Id) ?? "The wallet is still loading. Try again in a moment.");
        var rate = chosen is { } c ? CheckRate(c) : (await RatesAsync()).Normal;
        var all = Unspent(w.Info.Btc);
        var coins = all.Where(c => c.Ready).Select(c => c.Coin).OrderByDescending(c => c.Value).ToList();
        long Fee(int inputs, bool change) => (long)Math.Ceiling(BtcTransaction.VirtualSize(inputs, change ? [script.Length, 22] : [script.Length]) * rate);
        if (coins.Count == 0) throw new WalletException(all.Count > 0 ? "The coins of this wallet are still waiting for a block." : "There is no BTC on Bitcoin in this wallet yet.");
        if (value is null)
        {
            var most = coins.Take(MaxInputs).ToList();
            var fee = Fee(most.Count, false);
            var rest = most.Sum(c => c.Value) - fee;
            if (rest < MinPayment) throw new WalletException("The balance is smaller than the network fee.");
            return new(to, rest, fee, most, [new(rest, script)], "", 0);
        }
        if (value < MinPayment) throw new WalletException($"The smallest payment is {Amount.Format(MinPayment)} BTC.");
        long sum = 0;
        for (int n = 1; n <= Math.Min(coins.Count, MaxInputs); n++)
        {
            sum += coins[n - 1].Value;
            if (sum < value + Fee(n, false)) continue;
            var inputs = coins.Take(n).ToList();
            var change = sum - value.Value - Fee(n, true);
            if (change < MinPayment) return new(to, value.Value, sum - value.Value, inputs, [new(value.Value, script)], "", 0);
            var back = w.Info.SingleKey ? w.BtcAddresses[0][0] : w.BtcAddresses[1][(int)w.Info.Btc.NextChange];
            List<BtcOutput> outputs = [new(value.Value, script), new(change, BtcAddress.Parse(back, Net).Script)];
            if (RandomNumberGenerator.GetInt32(2) == 1) outputs.Reverse(); // do not show which output is the change
            return new(to, value.Value, Fee(n, true), inputs, outputs, back, change);
        }
        if (coins.Count > MaxInputs && coins.Sum(c => c.Value) > value) throw new WalletException("This payment needs too many small coins at once. Send it in smaller parts.");
        var have = coins.Sum(c => c.Value);
        throw new WalletException(value > have ? $"Not enough BTC. You have {Units.Format(have, 8)}." : $"Not enough BTC. With the network fee this needs {Units.Format(value.Value + Fee(coins.Count, false), 8)} BTC.");
    }

    /// <summary>Sign and send. Returns the transaction id.</summary>
    public async Task<string> SendAsync(OpenWallet w, BtcPayment p, string note)
    {
        await _sending.WaitAsync();
        try
        {
            if (vault.Closed) throw new WalletException("The app is locked. Nothing was sent.");
            var b = w.Info.Btc;
            var ready = Unspent(b).Where(c => c.Ready).Select(c => c.Coin).ToHashSet();
            if (!p.Inputs.All(ready.Contains)) throw new WalletException("The coins of this wallet changed meanwhile. Check the payment and send it again.");
            var tx = new BtcTransaction(p.Inputs, p.Outputs);
            byte[] raw;
            using (var keys = vault.Keys(w.Info)) raw = tx.Sign(c => { var o = w.BtcOwn[c.Address]; return keys.BtcKey(o.Chain, o.Index, Net); }, Net);
            var entry = new BtcTx { Id = tx.TxId(), Time = DateTimeOffset.UtcNow, Fee = p.Fee, In = [.. p.Inputs], ToOthers = p.Value, Other = p.Address, Raw = Convert.ToHexStringLower(raw) };
            if (p.Change.Length > 0)
            {
                var script = BtcAddress.Parse(p.Change, Net).Script;
                entry.Out.Add(new(entry.Id, (uint)p.Outputs.ToList().FindIndex(o => o.Script.AsSpan().SequenceEqual(script)), p.ChangeValue, p.Change));
            }
            // Remember it first. If the connection breaks now, nobody knows whether the payment arrived, and it must not be paid twice.
            var next = b.NextChange;
            b.Txs.Add(entry);
            if (p.Change.Length > 0 && !w.Info.SingleKey) b.NextChange = Math.Max(next, w.BtcOwn[p.Change].Index + 1);
            if (note.Trim().Length > 0) w.Info.Notes[entry.Id] = note.Trim();
            try { vault.Save(); }
            catch { Forget(); throw; }
            try { await SendAsync(Url + "/tx", entry.Raw, default); }
            catch (RpcException e) when (!e.Message.Contains("already", StringComparison.OrdinalIgnoreCase))
            {
                Forget();
                vault.Save();
                throw new WalletException($"The network did not accept the payment, and nothing was sent. ({e.Message})");
            }
            catch (Exception e) when (e is HttpRequestException or RpcException) { } // it is offered again until the network has it
            Derive(w);
            Count(w);
            if (w.BtcAgain != DateTime.MaxValue) w.BtcAgain = DateTime.UtcNow.AddSeconds(new Uri(Url).IsLoopback ? 1 : 10);
            return entry.Id;

            void Forget() { b.Txs.Remove(entry); b.NextChange = next; w.Info.Notes.Remove(entry.Id); }
        }
        finally { _sending.Release(); }
    }

    // ---------------------------------------------------------------- speed up (replace by fee)

    /// <summary>An own payment that waits for a block and that this app made, so it can send it again with a higher fee.
    /// Every payment of this wallet allows that (sequence 0xfffffffd).</summary>
    public static bool CanSpeedUp(OpenWallet w, BtcTx t) =>
        t is { Outgoing: true, Height: 0, Failed: false, Mined: false } && t.Raw.Length > 0 && t.Other.Length > 0 && t.ToOthers > 0 && t.Out.Count <= 1 && t.In.All(c => w.BtcOwn.ContainsKey(c.Address));

    /// <summary>What it pays now, in sat/vB.</summary>
    public double RateOf(BtcTx t)
    {
        var script = BtcAddress.Parse(t.Other, Net).Script;
        return t.Fee / (double)BtcTransaction.VirtualSize(t.In.Count, t.Out.Count == 0 ? [script.Length] : [script.Length, 22]);
    }

    /// <summary>The same payment, same amount to the same address, with a higher fee taken from its change.</summary>
    public BtcPayment PlanSpeedUp(OpenWallet w, BtcTx t, double rate)
    {
        if (!CanSpeedUp(w, t)) throw new WalletException("This payment can no longer be sped up.");
        rate = CheckRate(rate);
        var old = RateOf(t);
        if (rate <= old) throw new WalletException($"The new fee must be higher than now ({old:0.#} sat/vB).");
        var script = BtcAddress.Parse(t.Other, Net).Script;
        var change = t.Out.FirstOrDefault();
        if (change is null) throw new WalletException("This payment has no change to pay a higher fee from. It sent everything.");
        var size = BtcTransaction.VirtualSize(t.In.Count, [script.Length, 22]);
        // The network wants the new fee higher than the old by at least 1 sat for each vbyte.
        var fee = Math.Max((long)Math.Ceiling(size * rate), t.Fee + size);
        var left = change.Value - (fee - t.Fee);
        if (left < 0) throw new WalletException($"The change of this payment is too small for this fee. The highest possible is about {Math.Floor((t.Fee + change.Value) / (double)size * 10) / 10:0.#} sat/vB.");
        if (left < MinPayment) return new(t.Other, t.ToOthers, t.Fee + change.Value, t.In, [new(t.ToOthers, script)], "", 0);
        List<BtcOutput> outputs = [new(t.ToOthers, script), new(left, BtcAddress.Parse(change.Address, Net).Script)];
        if (RandomNumberGenerator.GetInt32(2) == 1) outputs.Reverse();
        return new(t.Other, t.ToOthers, fee, t.In, outputs, change.Address, left);
    }

    /// <summary>Sign and send the faster payment. The first one stays until the network took the new one. Returns the new transaction id.</summary>
    public async Task<string> SpeedUpAsync(OpenWallet w, BtcTx old, BtcPayment p)
    {
        await _sending.WaitAsync();
        try
        {
            if (vault.Closed) throw new WalletException("The app is locked. Nothing was sent.");
            var b = w.Info.Btc;
            // A refresh meanwhile puts a fresh copy in the list, so it is found by its id.
            old = b.Txs.Find(t => t.Id == old.Id) ?? old;
            if (!b.Txs.Contains(old) || !CanSpeedUp(w, old)) throw new WalletException("This payment got into a block meanwhile, or was replaced. Nothing was sent.");
            var tx = new BtcTransaction(p.Inputs, p.Outputs);
            byte[] raw;
            using (var keys = vault.Keys(w.Info)) raw = tx.Sign(c => { var o = w.BtcOwn[c.Address]; return keys.BtcKey(o.Chain, o.Index, Net); }, Net);
            var entry = new BtcTx { Id = tx.TxId(), Time = old.Time, Fee = p.Fee, In = [.. p.Inputs], ToOthers = p.Value, Other = p.Address, Raw = Convert.ToHexStringLower(raw) };
            if (p.Change.Length > 0)
            {
                var script = BtcAddress.Parse(p.Change, Net).Script;
                entry.Out.Add(new(entry.Id, (uint)p.Outputs.ToList().FindIndex(o => o.Script.AsSpan().SequenceEqual(script)), p.ChangeValue, p.Change));
            }
            // Only a payment that the network took replaces the first one, so a refusal changes nothing here.
            try { await SendAsync(Url + "/tx", entry.Raw, default); }
            catch (RpcException e) { throw new WalletException($"The network did not take the faster payment. The first one still waits. ({e.Message})"); }
            catch (HttpRequestException) { throw new WalletException("The server did not answer. The first payment still waits; try again in a moment."); }
            var i = b.Txs.IndexOf(old);
            if (i >= 0) b.Txs[i] = entry; else b.Txs.Add(entry);
            b.Replaced.Add(old.Id);
            if (b.Replaced.Count > 100) b.Replaced.RemoveAt(0);
            if (w.Info.Notes.Remove(old.Id, out var note)) w.Info.Notes[entry.Id] = note;
            vault.Save();
            Count(w);
            if (w.BtcAgain != DateTime.MaxValue) w.BtcAgain = DateTime.UtcNow.AddSeconds(new Uri(Url).IsLoopback ? 1 : 10);
            return entry.Id;
        }
        finally { _sending.Release(); }
    }
}
