// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Text.Json;
using Bitgem.Wallet;

namespace Bitgem.Explorer;

/// <summary>A transaction waiting in the mempool.</summary>
public sealed record Waiting(string Id, int VSize, long Fee, long Time, double Rate, double PackageRate);

/// <summary>One of the next blocks as the mempool would fill them, by fee.</summary>
public sealed record Projected(int Txs, int VSize, long Fees, double MinRate, double MedianRate, double MaxRate);

/// <summary>One point of the mempool history, every 10 seconds. What came in since the point before, per second: payments and virtual bytes.</summary>
public sealed record Sample(long Time, int Count, long VSize, double Incoming, double IncomingVSize);

/// <summary>Follows the node: the chain index, the mempool and the network figures.</summary>
public sealed class Explorer(Node node, Network net) : IDisposable
{
    public const int Window = 60;
    public int BlockSeconds => net.BlockSeconds;
    public ChainIndex Index { get; } = new();
    public Network Net => net;
    public Node Node => node;
    private readonly object _lock = new();
    private List<Waiting> _mempool = [];
    private List<Projected> _projected = [];
    private readonly List<Sample> _history = [];
    private readonly HashSet<string> _seen = [];
    private readonly Dictionary<string, long> _values = [];
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public bool Connected { get; private set; }
    public string? Problem { get; private set; }
    public double NetworkSpeed { get; private set; }
    public double MinimumRate { get; private set; } = 0.1;
    public long MempoolBytes { get; private set; }
    public long MempoolLimit { get; private set; }
    public int BlockVSize { get; private set; } = 1_000_000;
    public List<Waiting> Mempool { get { lock (_lock) return _mempool; } }
    public List<Projected> Upcoming { get { lock (_lock) return _projected; } }
    public long? ValueOf(string id) { lock (_lock) return _values.TryGetValue(id, out var v) ? v : null; }
    public List<Sample> History { get { lock (_lock) return [.. _history]; } }

    /// <summary>Set by --wallet-api: keep every waiting transaction whole, for phone wallets (see WalletApi).</summary>
    public bool KeepWaiting { get; set; }
    private Dictionary<string, TxInfo> _waitingTxs = [];
    /// <summary>The waiting transactions, read as the index reads chain ones. Empty unless <see cref="KeepWaiting"/>.</summary>
    public List<TxInfo> WaitingTxs { get { lock (_lock) return [.. _waitingTxs.Values]; } }

    public void Start() => _loop = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        double sampledAt = double.MinValue;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (!Connected) Connected = await node.JoinAsync(_stop.Token);
                if (!Connected) { Problem = "Waiting for the Bitgem node"; }
                else
                {
                    await RefreshAsync(clock.Elapsed.TotalSeconds - sampledAt >= 10);
                    if (clock.Elapsed.TotalSeconds - sampledAt >= 10) sampledAt = clock.Elapsed.TotalSeconds;
                    Problem = null;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is HttpRequestException or IOException or RpcException or JsonException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
            {
                // The node went away or was restarted by another app: find it again.
                Connected = false;
                Problem = "Lost the Bitgem node, looking for it again";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Never stop following the chain without saying so.
                Problem = "Could not read the chain: " + e.Message;
            }
            try { await Task.Delay(Connected ? 2000 : 3000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One round: new blocks, then the mempool. The loop calls it every 2 seconds; tests call it themselves.</summary>
    public async Task RefreshAsync(bool sample = true)
    {
        await Index.SyncAsync(node, _stop.Token);
        Net.Reached(Index.Height);
        await MempoolAsync(sample);
        if (_validatorsAt != Index.Height) await ValidatorsAsync();
    }

    private int _validatorsAt = -1;
    /// <summary>The validators by the address that gets their reward, which is also the one of their pool's fee. Those that left stay while this runs.</summary>
    private readonly Dictionary<string, (string Id, string Name)> _payees = [];

    private async Task ValidatorsAsync()
    {
        int height = Index.Height;
        try
        {
            foreach (var v in (await node.CallAsync("listvalidators", null, _stop.Token)).EnumerateArray())
            {
                string id = v.GetProperty("id").GetString()!, name = v.GetProperty("name").GetString() ?? "";
                string? to; lock (_lock) to = _payees.FirstOrDefault(p => p.Value.Id == id).Key;
                // The reward address never changes, the name can.
                to ??= (await node.CallAsync("getvalidator", null, _stop.Token, id)).TryGetProperty("rewardaddress", out var a) ? a.GetString() : null;
                if (to is not null) lock (_lock) _payees[to] = (id, name);
            }
        }
        catch (RpcException) { } // a node without validators
        _validatorsAt = height;
    }

    /// <summary>
    /// The validator whose pool found a block, or null: the open pool, a pool without a fee, or no pool. The last payment of
    /// such a pool is its fee (Core/Pool.cs Payments): whole percents of the block, to the validator's reward address.
    /// </summary>
    public (string Id, string Name)? PoolOf(BlockInfo b)
    {
        if (!b.Pool) return null;
        var (to, fee) = b.Paid[^1];
        long part = b.Paid.Sum(p => p.Value) / 100;
        if (part == 0 || fee % part != 0 || fee / part is < 1 or > PoolOffer.MaxFee) return null;
        lock (_lock) return _payees.TryGetValue(to, out var v) ? v : null;
    }

    private async Task MempoolAsync(bool sample)
    {
        var raw = await node.CallAsync("getrawmempool", null, _stop.Token, true);
        var list = new List<Waiting>();
        foreach (var p in raw.EnumerateObject())
        {
            var e = p.Value;
            var fees = e.GetProperty("fees");
            long fee = ChainIndex.Ors(fees.GetProperty("base")), vsize = e.GetProperty("vsize").GetInt64();
            long ancestorFee = ChainIndex.Ors(fees.GetProperty("ancestor")), ancestorSize = Math.Max(1, e.GetProperty("ancestorsize").GetInt64());
            double rate = (double)fee / Math.Max(1, vsize);
            list.Add(new(p.Name, (int)vsize, fee, e.GetProperty("time").GetInt64(), rate, Math.Min(rate, (double)ancestorFee / ancestorSize)));
        }
        var info = await node.CallAsync("getmempoolinfo", null, _stop.Token);
        // The node gives GEM per 1000 virtual bytes.
        MinimumRate = ChainIndex.Ors(info.GetProperty("mempoolminfee")) / 1000.0;
        MempoolBytes = info.GetProperty("usage").GetInt64();
        MempoolLimit = info.GetProperty("maxmempool").GetInt64();
        if (sample)
        {
            try { NetworkSpeed = (await node.CallAsync("getnetworkhashps", null, _stop.Token, Window)).GetDouble(); } catch (RpcException) { }
        }
        // The amounts of the newest waiting payments, for the dashboard. The mempool list of the node has no amounts.
        foreach (var w in list.OrderByDescending(w => w.Time).Take(6))
        {
            bool known; lock (_lock) known = _values.ContainsKey(w.Id);
            if (known) continue;
            try
            {
                var t = await node.CallAsync("getrawtransaction", null, _stop.Token, w.Id, true);
                var value = t.GetProperty("vout").EnumerateArray().Sum(o => ChainIndex.Ors(o.GetProperty("value")));
                lock (_lock) _values[w.Id] = value;
            }
            catch (RpcException) { } // already in a block
        }
        if (KeepWaiting)
        {
            Dictionary<string, TxInfo> old;
            lock (_lock) old = _waitingTxs;
            var now = new Dictionary<string, TxInfo>();
            foreach (var w in list)
            {
                if (old.TryGetValue(w.Id, out var known)) { now[w.Id] = known; continue; }
                if (now.Count - old.Count > 2000) continue; // a flood: the rest next round
                try { var t = Index.Read(await node.CallAsync("getrawtransaction", null, _stop.Token, w.Id, true)); t.Time = w.Time; now[w.Id] = t; }
                catch (RpcException) { } // already in a block
            }
            lock (_lock) _waitingTxs = now;
        }
        var projected = Project(list, BlockVSize);
        lock (_lock)
        {
            bool first = _history.Count == 0; // what waits when this starts did not just come in
            var added = list.Where(w => _seen.Add(w.Id)).ToList();
            int fresh = first ? 0 : added.Count;
            long freshVSize = first ? 0 : added.Sum(w => (long)w.VSize);
            if (_seen.Count > 100_000) { _seen.Clear(); foreach (var w in list) _seen.Add(w.Id); }
            _mempool = list;
            if (_values.Count > 50) foreach (var id in _values.Keys.Where(k => !list.Any(w => w.Id == k)).ToList()) _values.Remove(id);
            _projected = projected;
            if (sample)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var since = _history.Count == 0 ? 10 : Math.Max(1, now - _history[^1].Time);
                _history.Add(new(now, list.Count, list.Sum(w => (long)w.VSize), _history.Count == 0 ? 0 : (double)_pendingNew / since, _history.Count == 0 ? 0 : (double)_pendingVSize / since));
                (_pendingNew, _pendingVSize) = (0, 0);
                if (_history.Count > 720) _history.RemoveAt(0); // two hours
            }
            _pendingNew += fresh;
            _pendingVSize += freshVSize;
        }
    }
    private int _pendingNew;
    private long _pendingVSize;

    /// <summary>Fills the next blocks with the waiting transactions, the best paying first, as a miner would.</summary>
    public static List<Projected> Project(List<Waiting> waiting, int blockVSize, int blocks = 8)
    {
        var sorted = waiting.OrderByDescending(w => w.PackageRate).ThenBy(w => w.Time).ToList();
        var result = new List<Projected>();
        var current = new List<Waiting>();
        long size = 0;
        void Close()
        {
            if (current.Count == 0) return;
            var rates = current.Select(w => w.Rate).OrderBy(r => r).ToList();
            result.Add(new(current.Count, (int)size, current.Sum(w => w.Fee), rates[0], rates[rates.Count / 2], rates[^1]));
            current = [];
            size = 0;
        }
        foreach (var w in sorted)
        {
            // The last block takes all that is left, as mempool.space shows it.
            if (size + w.VSize > blockVSize && result.Count < blocks - 1) Close();
            current.Add(w);
            size += w.VSize;
        }
        Close();
        return result;
    }

    /// <summary>Fee per virtual byte to pay for each speed, in ors.</summary>
    public (double None, double Low, double Medium, double High) Fees()
    {
        var p = Upcoming;
        double min = MinimumRate;
        double Of(int i) => i < p.Count && p[i].VSize >= BlockVSize / 2 ? Math.Max(min, p[i].MedianRate) : min;
        double high = Of(0), medium = Math.Min(high, Of(1)), low = Math.Min(medium, Of(2));
        return (min, low, medium, high);
    }

    /// <summary>Average seconds between the last blocks, and how the difficulty changed over them.</summary>
    public (double Seconds, double Change, int Blocks) Pace()
    {
        var b = Index.Newest(Window + 1);
        if (b.Count < 2) return (BlockSeconds, 0, 0);
        double seconds = (double)(b[0].Time - b[^1].Time) / (b.Count - 1);
        double change = b[^1].Difficulty == 0 ? 0 : b[0].Difficulty / b[^1].Difficulty - 1;
        return (seconds, change, b.Count - 1);
    }

    public void Dispose() { _stop.Cancel(); try { _loop?.Wait(5000); } catch (AggregateException) { } _stop.Dispose(); }
}
