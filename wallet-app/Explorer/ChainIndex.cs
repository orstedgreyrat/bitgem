// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Text.Json;
using Bitgem.Wallet;

namespace Bitgem.Explorer;

/// <summary>What the explorer knows about a block.</summary>
public sealed record BlockInfo(int Height, string Hash, string Previous, long Time, int Txs, int Size, int Weight, long Fees, long Reward,
    double MinRate, double MedianRate, double MaxRate, List<Payee> Paid, bool Pool, double Difficulty, uint Nonce, string Bits);

public sealed record Payee(string Address, long Value);

/// <summary>An input: which output it spends, and how it was signed.</summary>
public sealed record TxIn(string? PrevTx, int PrevN, string? Address, long Value, string Signature, int WitnessBytes);

public sealed class TxOut(string? address, long value, string kind)
{
    public string? Address { get; } = address;
    public long Value { get; } = value;
    /// <summary>"gem" for a GEM address, "data" for OP_RETURN, else the type the node names.</summary>
    public string Kind { get; } = kind;
    public string? SpentBy { get; set; }
}

public sealed class TxInfo
{
    public required string Id { get; init; }
    public required List<TxIn> Ins { get; init; }
    public required List<TxOut> Outs { get; init; }
    public bool Coinbase { get; init; }
    /// <summary>The second transaction of a block with contract payouts: GEM that leave contract accounts as coins.</summary>
    public bool Settlement { get; init; }
    /// <summary>Pays a ticket or a validator's bond back. With the reward and the penalty in it, its fee cannot be read from its amounts.</summary>
    public bool Stake { get; init; }
    public long Fee { get; init; }
    public int VSize { get; init; }
    public int Size { get; init; }
    /// <summary>-1 while it waits in the mempool.</summary>
    public int Height { get; set; } = -1;
    public long Time { get; set; }
    /// <summary>Fee per virtual byte in ors.</summary>
    public double Rate => VSize == 0 ? 0 : (double)Fee / VSize;
}

/// <summary>An address that has GEM now. Kind as in <see cref="TxOut.Kind"/>.</summary>
public sealed record Holder(string Address, long Balance, string Kind, int Txs);

public sealed class AddressInfo
{
    public long Received, Sent;
    /// <summary>Transactions in the chain, oldest first.</summary>
    public readonly List<string> Txs = [];
}

/// <summary>
/// The whole chain as the explorer needs it: blocks, transactions, which output each input spends, and the history of
/// every address. Bitgem nodes keep no address index, so the explorer builds its own from the blocks.
/// Kept in memory; a new coin has a small chain. Follows the node's best chain, also when it changes (reorganization).
/// </summary>
public sealed partial class ChainIndex
{
    private readonly object _lock = new();
    private readonly List<BlockInfo> _blocks = [];
    private readonly Dictionary<string, int> _heightOf = [];
    private readonly Dictionary<string, TxInfo> _txs = [];
    private readonly Dictionary<int, List<string>> _txsOf = [];
    private readonly Dictionary<string, AddressInfo> _addresses = [];

    public int Height { get { lock (_lock) return _blocks.Count - 1; } }
    public string? TipHash { get { lock (_lock) return _blocks.Count == 0 ? null : _blocks[^1].Hash; } }

    public BlockInfo? Block(int height) { lock (_lock) return height >= 0 && height < _blocks.Count ? _blocks[height] : null; }
    public BlockInfo? Block(string hash) { lock (_lock) return _heightOf.TryGetValue(hash, out var h) ? _blocks[h] : null; }
    public List<BlockInfo> Newest(int count) { lock (_lock) return [.. Enumerable.Range(0, Math.Min(count, _blocks.Count)).Select(i => _blocks[^(i + 1)])]; }
    public List<TxInfo> TxsOf(int height) { lock (_lock) return _txsOf.TryGetValue(height, out var l) ? [.. l.Select(id => _txs[id])] : []; }
    public TxInfo? Tx(string id) { lock (_lock) return _txs.GetValueOrDefault(id); }
    public (long Received, long Sent, List<TxInfo> Txs)? Address(string address)
    {
        lock (_lock) return _addresses.TryGetValue(address, out var a) ? (a.Received, a.Sent, [.. a.Txs.AsEnumerable().Reverse().Select(id => _txs[id])]) : null;
    }
    [System.Text.RegularExpressions.GeneratedRegex("^6a(?:4d....|4c..|[0-4][0-9a-f])47454d53(?:02|07|09)([0-9a-f]{2})")]
    private static partial System.Text.RegularExpressions.Regex BondRecord();

    private (string Tip, List<Holder> List) _holders = ("", []);
    /// <summary>Every address that has GEM, the largest balance first. GEM in contract accounts are not coins of an address and are not here.</summary>
    public List<Holder> Holders()
    {
        lock (_lock)
        {
            var tip = _blocks.Count == 0 ? "" : _blocks[^1].Hash;
            if (_holders.Tip != tip)
                _holders = (tip, [.. _addresses.Where(a => a.Value.Received > a.Value.Sent && !a.Key.StartsWith("0x"))
                    .Select(a => new Holder(a.Key, a.Value.Received - a.Value.Sent, _txs[a.Value.Txs[0]].Outs.FirstOrDefault(o => o.Address == a.Key)?.Kind ?? "gem", a.Value.Txs.Count))
                    .OrderByDescending(h => h.Balance).ThenBy(h => h.Address, StringComparer.Ordinal)]);
            return _holders.List;
        }
    }

    /// <summary>For a phone wallet: the unspent outputs of these addresses, and their transactions, newest first.</summary>
    public (List<(TxInfo Tx, int N)> Coins, List<TxInfo> Txs, List<string> Used) Wallet(IEnumerable<string> addresses)
    {
        lock (_lock)
        {
            var coins = new List<(TxInfo, int)>();
            var txs = new Dictionary<string, TxInfo>();
            var used = new List<string>();
            foreach (var address in addresses)
            {
                if (!_addresses.TryGetValue(address, out var a)) continue;
                used.Add(address);
                foreach (var id in a.Txs)
                {
                    var t = _txs[id];
                    if (!txs.TryAdd(id, t)) continue;
                }
            }
            var own = addresses.ToHashSet();
            foreach (var t in txs.Values)
                for (int n = 0; n < t.Outs.Count; n++)
                    if (t.Outs[n].SpentBy is null && t.Outs[n].Address is { } ad && own.Contains(ad)) coins.Add((t, n));
            return (coins, [.. txs.Values.OrderByDescending(t => t.Height)], used);
        }
    }

    /// <summary>The output that a mempool transaction spends, if the chain has it.</summary>
    public TxOut? Output(string tx, int n) { lock (_lock) return _txs.TryGetValue(tx, out var t) && n >= 0 && n < t.Outs.Count ? t.Outs[n] : null; }

    /// <summary>Brings the index to the node's best chain. Returns how many blocks were added.</summary>
    public async Task<int> SyncAsync(Node node, CancellationToken stop)
    {
        int added = 0;
        var best = (await node.CallAsync("getblockcount", null, stop)).GetInt32();
        // Blocks that are no longer in the best chain go first, newest first.
        while (Height >= 0)
        {
            var at = Math.Min(Height, best);
            var hash = (await node.CallAsync("getblockhash", null, stop, at)).GetString()!;
            if (Height <= best && hash == TipHash) break;
            lock (_lock) Remove();
        }
        while (Height < best && !stop.IsCancellationRequested)
        {
            var hash = (await node.CallAsync("getblockhash", null, stop, Height + 1)).GetString()!;
            var block = await node.CallAsync("getblock", null, stop, hash, 2);
            // The chain moved on while reading: start over at the next call.
            if (Height >= 0 && block.GetProperty("previousblockhash").GetString() != TipHash) return added;
            lock (_lock) Add(block);
            added++;
        }
        return added;
    }

    /// <summary>Reads a transaction as the node gives it (getblock 2 or getrawtransaction 1). Inputs get their value and address from the index.</summary>
    public TxInfo Read(JsonElement t, long? fee = null)
    {
        lock (_lock) return ReadLocked(t, fee);
    }

    private TxInfo ReadLocked(JsonElement t, long? fee)
    {
        var ins = new List<TxIn>();
        bool coinbase = false, settlement = false;
        foreach (var i in t.GetProperty("vin").EnumerateArray())
        {
            if (i.TryGetProperty("coinbase", out _)) { coinbase = true; ins.Add(new(null, 0, null, 0, "None, new coins", 0)); continue; }
            var prev = i.GetProperty("txid").GetString()!;
            // The settlement spends nothing: its input is 0…0 with index 0xfffffffe.
            if (i.GetProperty("vout").GetInt64() == 0xfffffffe && prev.All(c => c == '0')) { settlement = true; ins.Add(new(null, 0, null, 0, "None, paid out by the network", 0)); continue; }
            var n = i.GetProperty("vout").GetInt32();
            var o = _txs.TryGetValue(prev, out var p) && n < p.Outs.Count ? p.Outs[n] : null;
            var witness = i.TryGetProperty("txinwitness", out var w) ? w.EnumerateArray().Select(x => x.GetString()!.Length / 2).ToList() : [];
            ins.Add(new(prev, n, o?.Address, o?.Value ?? 0, SignatureOf(witness), witness.Sum()));
        }
        // A record says which output is the bond of a validator: "GEMS", the kind (2 and 7 a new bond, 9 more GEM in it), the output.
        var bonds = t.GetProperty("vout").EnumerateArray().Select(o => BondRecord().Match(o.GetProperty("scriptPubKey").GetProperty("hex").GetString() ?? ""))
            .Where(m => m.Success).Select(m => Convert.ToInt32(m.Groups[1].Value, 16)).ToHashSet();
        var outs = t.GetProperty("vout").EnumerateArray().Select((o, at) =>
        {
            var s = o.GetProperty("scriptPubKey");
            var type = s.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "";
            var address = s.TryGetProperty("address", out var a) ? a.GetString() : null;
            var hex = s.GetProperty("hex").GetString() ?? "";
            // A contract call (OP_4 and 20 bytes): booked under the account it names, as 0x...
            if (hex.Length == 44 && hex.StartsWith("5414")) return new TxOut("0x" + hex[4..], Ors(o.GetProperty("value")), "call");
            var kind = type == "nulldata" ? "data" : hex.StartsWith("5320") || hex.StartsWith("5620") ? bonds.Contains(at) ? "bond" : "stake" : address is not null && hex.StartsWith("5220") ? "gem" : address is not null && hex.StartsWith("5520") ? "vault" : type;
            return new TxOut(address, Ors(o.GetProperty("value")), kind);
        }).ToList();
        var stake = ins.Any(i => i.PrevTx is not null && _txs.TryGetValue(i.PrevTx, out var p) && i.PrevN < p.Outs.Count && p.Outs[i.PrevN].Kind is "stake" or "bond");
        long f = stake ? 0 : fee ?? (t.TryGetProperty("fee", out var fe) ? Ors(fe) : coinbase || settlement ? 0 : Math.Max(0, ins.Sum(i => i.Value) - outs.Sum(o => o.Value)));
        return new TxInfo
        {
            Id = t.GetProperty("txid").GetString()!,
            Ins = ins,
            Outs = outs,
            Coinbase = coinbase,
            Settlement = settlement,
            Stake = stake,
            Fee = coinbase ? 0 : f,
            VSize = t.GetProperty("vsize").GetInt32(),
            Size = t.GetProperty("size").GetInt32(),
        };
    }

    /// <summary>GEM coins are spent with an ML-DSA-44 signature and its public key: quantum-resistant. A third item is the call of a contract call, signed with the same key.</summary>
    public static string SignatureOf(List<int> witness) =>
        // A vault: both signatures with their public keys, and for its ticket or bond the height.
        witness.Count is 4 or 5 && witness[0] == Mldsa.SignatureSize && witness[1] == Mldsa.PublicKeySize && witness[2] == Slhdsa.SignatureSize && witness[3] == Slhdsa.PublicKeySize ? "ML-DSA-44 + SLH-DSA" :
        witness.Count is 2 or 3 && witness[0] == Mldsa.SignatureSize && witness[1] == Mldsa.PublicKeySize ? "ML-DSA-44" : witness.Count == 0 ? "None" : "Other";

    /// <summary>Amounts come as decimal GEM; the explorer counts in ors.</summary>
    public static long Ors(JsonElement v) => (long)Math.Round(v.GetDecimal() * Amount.Coin);

    private void Add(JsonElement b)
    {
        int height = b.GetProperty("height").GetInt32();
        long time = b.GetProperty("time").GetInt64();
        var ids = new List<string>();
        var rates = new List<double>();
        long fees = 0;
        TxInfo? coinbase = null;
        foreach (var t in b.GetProperty("tx").EnumerateArray())
        {
            var tx = ReadLocked(t, null);
            tx.Height = height;
            tx.Time = time;
            _txs[tx.Id] = tx;
            ids.Add(tx.Id);
            if (tx.Coinbase) coinbase = tx;
            else if (!tx.Settlement && !tx.Stake) { fees += tx.Fee; rates.Add(tx.Rate); }
            foreach (var i in tx.Ins)
                if (i.PrevTx is not null && _txs.TryGetValue(i.PrevTx, out var p) && i.PrevN < p.Outs.Count)
                {
                    p.Outs[i.PrevN].SpentBy = tx.Id;
                    if (i.Address is not null) Book(i.Address, tx.Id, 0, i.Value);
                }
            foreach (var o in tx.Outs) if (o.Address is not null) Book(o.Address, tx.Id, o.Value, 0);
        }
        rates.Sort();
        var paid = coinbase?.Outs.Where(o => o.Address is not null && o.Value > 0).Select(o => new Payee(o.Address!, o.Value)).ToList() ?? [];
        // A pool block names its share in a 32-byte OP_RETURN and pays its members; a block of one miner pays one address,
        // or two when a part goes to that miner's validator.
        var pool = paid.Count > 1 && b.GetProperty("tx")[0].GetProperty("vout").EnumerateArray().Any(o => o.GetProperty("scriptPubKey").GetProperty("hex").GetString() is { Length: 68 } h && h.StartsWith("6a20"));
        _blocks.Add(new BlockInfo(height, b.GetProperty("hash").GetString()!, b.TryGetProperty("previousblockhash", out var pr) ? pr.GetString()! : "", time,
            ids.Count, b.GetProperty("size").GetInt32(), b.GetProperty("weight").GetInt32(), fees, coinbase?.Outs.Sum(o => o.Value) ?? 0,
            rates.Count == 0 ? 0 : rates[0], rates.Count == 0 ? 0 : rates[rates.Count / 2], rates.Count == 0 ? 0 : rates[^1], paid, pool,
            b.GetProperty("difficulty").GetDouble(), b.GetProperty("nonce").GetUInt32(), b.GetProperty("bits").GetString() ?? ""));
        _heightOf[_blocks[^1].Hash] = height;
        _txsOf[height] = ids;
    }

    private void Book(string address, string tx, long received, long sent)
    {
        if (!_addresses.TryGetValue(address, out var a)) _addresses[address] = a = new AddressInfo();
        a.Received += received;
        a.Sent += sent;
        if (a.Txs.Count == 0 || a.Txs[^1] != tx) a.Txs.Add(tx);
    }

    /// <summary>Takes the newest block back out, as if it had never been added.</summary>
    private void Remove()
    {
        var b = _blocks[^1];
        foreach (var id in _txsOf[b.Height].AsEnumerable().Reverse())
        {
            var tx = _txs[id];
            foreach (var o in tx.Outs) if (o.Address is not null) Unbook(o.Address, id, o.Value, 0);
            foreach (var i in tx.Ins)
                if (i.PrevTx is not null && _txs.TryGetValue(i.PrevTx, out var p) && i.PrevN < p.Outs.Count)
                {
                    p.Outs[i.PrevN].SpentBy = null;
                    if (i.Address is not null) Unbook(i.Address, id, 0, i.Value);
                }
            _txs.Remove(id);
        }
        _txsOf.Remove(b.Height);
        _heightOf.Remove(b.Hash);
        _blocks.RemoveAt(_blocks.Count - 1);
    }

    private void Unbook(string address, string tx, long received, long sent)
    {
        if (!_addresses.TryGetValue(address, out var a)) return;
        a.Received -= received;
        a.Sent -= sent;
        if (a.Txs.Count > 0 && a.Txs[^1] == tx) a.Txs.RemoveAt(a.Txs.Count - 1);
        if (a.Txs.Count == 0) _addresses.Remove(address);
    }
}
