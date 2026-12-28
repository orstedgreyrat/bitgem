// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bitgem.Wallet;

// Mining together without a server, in the way of P2Pool (see docs/POOL.md).
// The miners keep a chain of shares. Every share is a Bitgem block that met an easier target. Its coinbase pays
// the last shares in proportion to their work, so when a share also meets Bitgem's target, the block itself pays
// every member. Nobody holds the coins of others.

/// <summary>The numbers that all members must agree on.</summary>
/// <param name="Tag">Names the pool of a validator (<see cref="PoolOffer.Tag"/>); empty: the open pool.</param>
/// <param name="Fee">Percent of each block for <paramref name="FeeTo"/>.</param>
public sealed record PoolRules(int ShareSeconds = 10, int Window = 2160, int MaxOutputs = 2000, double StartSpeed = 1000, string Tag = "", int Fee = 0, string FeeTo = "")
{
    public const int MaxUncles = 4, UncleDepth = 3, Retarget = 60, MedianOf = 11;
    /// <summary>A share must not be more than this ahead of the clock of the one who checks it.</summary>
    public const int Ahead = 60;
    public static int PortOf(Network net) => net == Network.Main ? 24446 : net == Network.Test ? 34446 : 44446;
    /// <summary>The target of the first share: a pool of <see cref="StartSpeed"/> hashes a second.</summary>
    public BigInteger Start => BigInteger.Pow(2, 256) / new BigInteger(ShareSeconds * StartSpeed) - 1;
}

/// <summary>What a share says beside its block. Its hash is in an OP_RETURN output of the coinbase.</summary>
public sealed record ShareInfo(string Previous, string[] Uncles, string Address, long Height, BigInteger Target)
{
    /// <param name="pool">The tag of a validator's pool, so that its shares count nowhere else.</param>
    public byte[] Hash(Network net, string pool = "")
    {
        var text = (pool.Length == 0 ? "bitgem-share 1|" : $"bitgem-share 2|{pool}|") + $"{net.Hrp}|{Previous}|{string.Join(',', Uncles)}|{Address}|{Height}|{Target:x}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(text));
    }
    public byte[] Commitment(Network net, string pool = "") => [0x6a, 32, .. Hash(net, pool)];
}

/// <summary>A share as it travels between members.</summary>
public sealed class Share
{
    public required ShareInfo Info { get; init; }
    /// <summary>The whole header of 144 bytes.</summary>
    public required byte[] Header { get; init; }
    public required byte[] Coinbase { get; init; }
    public required List<byte[]> Branch { get; init; }

    public string Id => Convert.ToHexStringLower([.. BlockDraft.Twice(Header).Reverse()]);
    public uint Time => BinaryPrimitives.ReadUInt32LittleEndian(Header.AsSpan(68));
    public string MainPrevious => Convert.ToHexStringLower([.. Header[4..36].Reverse()]);
    /// <summary>The target of Bitgem in the header.</summary>
    public BigInteger MainTarget
    {
        get
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(Header.AsSpan(72));
            int size = (int)(bits >> 24);
            var mantissa = new BigInteger(bits & 0x7fffff);
            return size <= 3 ? mantissa >> 8 * (3 - size) : mantissa << 8 * (size - 3);
        }
    }

    public sealed record Wire(string Previous, string[] Uncles, string Address, long Height, string Target, string Header, string Coinbase, string[] Branch);
    public Wire ToWire() => new(Info.Previous, Info.Uncles, Info.Address, Info.Height, Info.Target.ToString("x"), Convert.ToHexStringLower(Header), Convert.ToHexStringLower(Coinbase), [.. Branch.Select(Convert.ToHexStringLower)]);
    public static Share FromWire(Wire w)
    {
        if (w.Uncles is null || w.Branch is null || w.Uncles.Length > PoolRules.MaxUncles || w.Branch.Length > 32 || w.Header?.Length != 288 || w.Coinbase is null || w.Coinbase.Length > 400_000)
            throw new FormatException("A share has the wrong size.");
        return new()
        {
            Info = new(w.Previous ?? "", w.Uncles, w.Address ?? "", w.Height, BlockDraft.Number(w.Target ?? "")),
            Header = Convert.FromHexString(w.Header),
            Coinbase = Convert.FromHexString(w.Coinbase),
            Branch = [.. w.Branch.Select(b => b.Length == 64 ? Convert.FromHexString(b) : throw new FormatException("A share has a wrong hash."))],
        };
    }

    /// <summary>Whether the coinbase carries the hash of <see cref="Info"/>.</summary>
    public bool Carries(Network net, string pool = "")
    {
        try { var c = Info.Commitment(net, pool); return Outputs().Any(o => o.Value == 0 && o.Script.AsSpan().SequenceEqual(c)); }
        catch (FormatException) { return false; }
    }

    /// <summary>The outputs of the coinbase. Throws <see cref="FormatException"/>.</summary>
    public List<(long Value, byte[] Script)> Outputs()
    {
        var b = Coinbase;
        int p = 4;
        ulong Var()
        {
            if (p >= b.Length) throw new FormatException("The coinbase is cut off.");
            var first = b[p++];
            ulong v = first < 253 ? first : first == 253 ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)) : first == 254 ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p)) : throw new FormatException("A number in the coinbase is too large.");
            p += first < 253 ? 0 : first == 253 ? 2 : 4;
            return v;
        }
        try
        {
            if (Var() != 1) throw new FormatException("A coinbase has one input.");
            p += 36;
            var script = (int)Var(); // read first: p moves
            p += script + 4;
            var count = Var();
            if (count > 10_000) throw new FormatException("The coinbase has too many outputs.");
            var list = new List<(long, byte[])>();
            for (ulong i = 0; i < count; i++)
            {
                var value = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(p));
                p += 8;
                var size = (int)Var();
                list.Add((value, b[p..(p + size)]));
                p += size;
            }
            if (p + 4 != b.Length) throw new FormatException("The coinbase has the wrong length.");
            return list;
        }
        catch (ArgumentOutOfRangeException) { throw new FormatException("The coinbase is cut off."); }
    }
}

/// <summary>A share that was checked, with its place in the chain.</summary>
public sealed class ShareNode
{
    public required Share Share { get; init; }
    /// <summary>Null for the first share, and for the oldest one kept, whose parent is not known here.</summary>
    public ShareNode? Parent { get; internal set; }
    public required long Height { get; init; }
    /// <summary>The work of this share and its uncles, and of all before it.</summary>
    public required BigInteger Total { get; init; }
    public required BigInteger Commitment { get; init; }
    [JsonIgnore] public ShareInfo Info => Share.Info;
    public static BigInteger Work(BigInteger target) => BigInteger.Pow(2, 256) / (target + 1);
}

/// <summary>The share chain. Not thread safe: the pool calls it under one lock.</summary>
public sealed class ShareChain(Network net, PoolRules rules)
{
    private readonly Dictionary<string, ShareNode> _nodes = [];
    public PoolRules Rules => rules;
    public ShareNode? Tip { get; private set; }
    public int Count => _nodes.Count;
    public ShareNode? Get(string id) => _nodes.GetValueOrDefault(id);
    public bool Has(string id) => _nodes.ContainsKey(id);

    /// <summary>The share of the chain under <paramref name="top"/> at this height.</summary>
    public static ShareNode? At(ShareNode? top, long height)
    {
        while (top is not null && top.Height > height) top = top.Parent;
        return top?.Height == height ? top : null;
    }

    public BigInteger NextTarget(ShareNode? parent)
    {
        if (parent is null) return rules.Start;
        var list = new List<ShareNode>();
        for (var n = parent; n is not null && list.Count <= PoolRules.Retarget; n = n.Parent) list.Add(n);
        list.Reverse();
        int count = list.Count - 1;
        if (count < 1) return parent.Info.Target;
        long t = rules.ShareSeconds, weighted = 0;
        BigInteger sum = 0;
        for (int i = 1; i <= count; i++)
        {
            long took = Math.Clamp((long)list[i].Share.Time - list[i - 1].Share.Time, 0, 6 * t);
            weighted += i * took;
            sum += list[i].Info.Target;
        }
        // LWMA-1, as for Bitgem blocks: newer shares count more.
        var next = sum * Math.Max(1, weighted) / (count * (long)count * (count + 1) / 2 * t);
        var last = parent.Info.Target;
        var capped = BigInteger.Min(BigInteger.Min(next, last * 2), BigInteger.Pow(2, 256) - 1);
        return BigInteger.Max(BigInteger.Max(capped, last / 2), 1);
    }

    public uint MedianTime(ShareNode? parent)
    {
        var times = new List<uint>();
        for (var n = parent; n is not null && times.Count < PoolRules.MedianOf; n = n.Parent) times.Add(n.Share.Time);
        if (times.Count == 0) return 0;
        times.Sort();
        return times[times.Count / 2];
    }

    /// <summary>Shares beside the chain that a new share on <paramref name="parent"/> may take in as uncles.</summary>
    public string[] UncleChoice(ShareNode? parent)
    {
        if (parent is null) return [];
        long height = parent.Height + 1;
        var taken = Taken(parent);
        return [.. _nodes.Values.Where(n => n.Height >= height - PoolRules.UncleDepth && n.Height < height && At(parent, n.Height) != n && n.Parent is { } p && At(parent, p.Height) == p && !taken.Contains(n.Share.Id))
            .OrderByDescending(n => n.Total).ThenBy(n => n.Share.Id, StringComparer.Ordinal).Take(PoolRules.MaxUncles).Select(n => n.Share.Id)];
    }

    /// <summary>Uncles already taken in by the last shares of the chain.</summary>
    private static HashSet<string> Taken(ShareNode? parent)
    {
        var taken = new HashSet<string>();
        for (var (n, i) = (parent, 0); n is not null && i <= PoolRules.UncleDepth + 1; n = n.Parent, i++) taken.UnionWith(n.Info.Uncles);
        return taken;
    }

    /// <summary>Who a new share pays, with weights: the share itself, its uncles and the window before it. At most <see cref="PoolRules.MaxOutputs"/> addresses.</summary>
    public List<(string Address, BigInteger Weight)> Weights(ShareNode? parent, ShareInfo info)
    {
        // The window before the share is the same for every member, so it is counted once until a new share comes.
        if (parent is not null && !_windows.ContainsKey(parent))
        {
            if (_windows.Count > 3) _windows.Clear();
            var all = new Dictionary<string, BigInteger>();
            int seen = 1;
            for (var n = parent; n is not null && seen < rules.Window; n = n.Parent, seen++) Tally(all, n.Info);
            var sorted = all.Select(x => (Address: x.Key, Weight: x.Value)).ToList();
            sorted.Sort(Larger);
            _windows[parent] = (all, sorted);
        }
        // The share itself changes only a few of the sums: those leave the sorted list and come back in their new place.
        var own = new Dictionary<string, BigInteger>();
        Tally(own, info);
        if (parent is null) return [.. own.Select(x => (x.Key, x.Value)).Order(Comparer<(string, BigInteger)>.Create(Larger)).Take(rules.MaxOutputs)];
        var (sums, before) = _windows[parent];
        var list = new List<(string Address, BigInteger Weight)>(before.Count + own.Count);
        foreach (var x in before) if (!own.ContainsKey(x.Address)) list.Add(x);
        foreach (var (address, more) in own)
        {
            var x = (address, sums.GetValueOrDefault(address) + more);
            int at = list.BinarySearch(x, Comparer<(string, BigInteger)>.Create(Larger));
            list.Insert(at < 0 ? ~at : at, x);
        }
        if (list.Count > rules.MaxOutputs) list.RemoveRange(rules.MaxOutputs, list.Count - rules.MaxOutputs);
        return list;
    }

    private readonly Dictionary<ShareNode, (Dictionary<string, BigInteger> Sums, List<(string Address, BigInteger Weight)> Sorted)> _windows = [];
    private static int Larger((string Address, BigInteger Weight) a, (string Address, BigInteger Weight) b) => b.Weight.CompareTo(a.Weight) is var c and not 0 ? c : string.CompareOrdinal(a.Address, b.Address);

    private readonly Dictionary<string, byte[]> _scripts = [];
    private byte[] ScriptOf(string address)
    {
        if (_scripts.TryGetValue(address, out var s)) return s;
        if (_scripts.Count > 10_000) _scripts.Clear();
        return _scripts[address] = BlockDraft.PayTo(address, net);
    }

    private void Tally(Dictionary<string, BigInteger> w, ShareInfo i)
    {
        void Add(string a, BigInteger v) => w[a] = w.GetValueOrDefault(a) + v;
        Add(i.Address, ShareNode.Work(i.Target));
        foreach (var u in i.Uncles)
        {
            if (Get(u) is not { } uncle) continue;
            var work = ShareNode.Work(uncle.Info.Target);
            // The uncle gets 80%, the share that takes it in the rest.
            Add(uncle.Info.Address, work * 4 / 5);
            Add(i.Address, work - work * 4 / 5);
        }
    }

    /// <summary>The outputs that pay <paramref name="reward"/>, followed by the commitment of the share.</summary>
    public List<(long Value, byte[] Script)> Payments(ShareNode? parent, ShareInfo info, long reward)
    {
        var weights = Weights(parent, info);
        var all = weights.Aggregate(BigInteger.Zero, (s, x) => s + x.Weight);
        long fee = reward / 100 * rules.Fee, rest = reward - fee;
        var parts = weights.Select(x => (x.Address, Value: (long)(rest * x.Weight / all))).ToList();
        // What rounding leaves goes to the largest part.
        parts[0] = (parts[0].Address, parts[0].Value + rest - parts.Sum(x => x.Value));
        if (fee > 0) parts.Add((rules.FeeTo, fee));
        var list = parts.Where(x => x.Value > 0).Select(x => (x.Value, ScriptOf(x.Address))).ToList();
        list.Add((0, info.Commitment(net, rules.Tag)));
        return list;
    }

    /// <summary>
    /// Whether everything that a share on <paramref name="parent"/> depends on is here: the whole window, or the chain
    /// down to its first share, and the uncles in it. A member that just joined does not have that for the oldest shares.
    /// </summary>
    public bool Complete(ShareNode? parent)
    {
        int need = Math.Max(rules.Window, PoolRules.Retarget + 1);
        for (var (n, seen) = (parent, 1); n is not null; n = n.Parent, seen++)
        {
            if (n.Info.Uncles.Any(u => !Has(u))) return false;
            if (seen >= need) return true;
            if (n.Parent is null) return n.Info.Previous.Length == 0;
        }
        return true;
    }

    /// <summary>
    /// Everything that can be checked without RandomX and without the node. Null: right. The parent must be known,
    /// except for history (<paramref name="history"/>), which a joining member takes on the work alone.
    /// </summary>
    public string? Check(Share s, DateTime now, bool history = false)
    {
        var i = s.Info;
        var parent = i.Previous.Length == 0 ? null : Get(i.Previous);
        if (i.Previous.Length > 0 && parent is null && !history) return "its parent is not known";
        if (parent is not null && i.Height != parent.Height + 1 || i.Previous.Length == 0 && i.Height != 0) return "wrong height";
        if (s.Time > new DateTimeOffset(now).ToUnixTimeSeconds() + PoolRules.Ahead) return "too far in the future";
        try { Bech32m.Read(i.Address, net); } catch (WalletException) { return "not an address of this network"; }
        if (i.Address != i.Address.ToLowerInvariant()) return "the address is not written in small letters";
        var root0 = s.Branch.Aggregate(BlockDraft.Twice(s.Coinbase), (h, b) => BlockDraft.Twice([.. h, .. b]));
        if (!root0.AsSpan().SequenceEqual(s.Header.AsSpan(36, 32))) return "the coinbase is not in the block";
        if (!s.Carries(net, rules.Tag)) return "the coinbase does not carry the share";
        if (parent is null && i.Previous.Length > 0 || !Complete(parent)) return null; // history: only its own work counts
        if (i.Target != NextTarget(parent)) return "wrong share target";
        if (s.Time <= MedianTime(parent) && parent is not null) return "too old";
        if (i.Uncles.Distinct().Count() != i.Uncles.Length) return "an uncle twice";
        var allowed = UncleChoiceAll(parent);
        foreach (var u in i.Uncles) if (!allowed.Contains(u)) return "an uncle that is not allowed";

        List<(long Value, byte[] Script)> outputs;
        try { outputs = s.Outputs(); } catch (FormatException e) { return e.Message; }
        if (outputs.Any(o => o.Value < 0)) return "a negative output";
        var reward = outputs.Sum(o => o.Value);
        var wanted = Payments(parent, i, reward);
        if (outputs.Count < wanted.Count || outputs.Count > wanted.Count + 1) return "wrong number of outputs";
        for (int k = 0; k < wanted.Count; k++)
            if (outputs[k].Value != wanted[k].Value || !outputs[k].Script.AsSpan().SequenceEqual(wanted[k].Script)) return "it does not pay what the share chain says";
        // Only the witness commitment of the block may follow.
        if (outputs.Count > wanted.Count && (outputs[^1].Value != 0 || outputs[^1].Script.Length != 38 || !outputs[^1].Script.AsSpan(0, 6).SequenceEqual((byte[])[0x6a, 0x24, 0xaa, 0x21, 0xa9, 0xed]))) return "an output that does not belong";
        return null;
    }

    /// <summary>All shares that may be uncles of a share on <paramref name="parent"/>, not only the best few.</summary>
    private HashSet<string> UncleChoiceAll(ShareNode? parent)
    {
        if (parent is null) return [];
        long height = parent.Height + 1;
        var taken = Taken(parent);
        return [.. _nodes.Values.Where(n => n.Height >= height - PoolRules.UncleDepth && n.Height < height && At(parent, n.Height) != n && n.Parent is { } p && At(parent, p.Height) == p && !taken.Contains(n.Share.Id)).Select(n => n.Share.Id)];
    }

    /// <summary>Adds a share that passed every check. True: it is the new tip.</summary>
    public bool Add(Share s, BigInteger commitment)
    {
        var parent = s.Info.Previous.Length == 0 ? null : Get(s.Info.Previous);
        var work = ShareNode.Work(s.Info.Target) + s.Info.Uncles.Select(Get).Where(u => u is not null).Aggregate(BigInteger.Zero, (a, u) => a + ShareNode.Work(u!.Info.Target));
        var node = new ShareNode { Share = s, Parent = parent, Height = s.Info.Height, Total = (parent?.Total ?? 0) + work, Commitment = commitment };
        _nodes[s.Id] = node;
        _windows.Clear();
        if (Tip is not null && node.Total <= Tip.Total) return false;
        Tip = node;
        Prune();
        return true;
    }

    private void Prune()
    {
        if (Tip is null || _nodes.Count < rules.Window * 2 + 200) return;
        var keep = Tip.Height - rules.Window - 50;
        foreach (var id in _nodes.Where(n => n.Value.Height < keep).Select(n => n.Key).ToList()) _nodes.Remove(id);
        // So that the old shares can go: the oldest one kept becomes the start.
        foreach (var n in _nodes.Values) if (n.Parent is { } p && !_nodes.ContainsKey(p.Share.Id)) n.Parent = null;
    }

    /// <summary>The shares of the chain, the newest first.</summary>
    public IEnumerable<ShareNode> Chain(int most)
    {
        int i = 0;
        for (var n = Tip; n is not null && i < most; n = n.Parent, i++) yield return n;
    }

    /// <summary>All shares, the oldest first, for saving.</summary>
    public List<ShareNode> All() => [.. _nodes.Values.OrderBy(n => n.Height)];
}

/// <summary>Mining together: the share chain, its checks and the connections to other members.</summary>
public sealed class PoolService : IDisposable
{
    private const int MaxLine = 16 << 20, MaxPeers = 2000, MaxNew = 200, Batch = 1000;
    private readonly Network _net;
    private readonly Node _node;
    private readonly ShareChain _chain;
    private readonly MiningEngine _checker;
    private readonly BigInteger _easiest;
    private readonly Action<string, bool> _log;
    private readonly string _file;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly System.Threading.Channels.Channel<(Share Share, Peer? From, bool History, BigInteger? Own)> _incoming = System.Threading.Channels.Channel.CreateUnbounded<(Share, Peer?, bool, BigInteger?)>();
    private readonly Dictionary<string, List<(Share, Peer?)>> _waiting = [];
    private readonly List<Peer> _peers = [];
    /// <summary>Members that may be reached, as host:port: from the settings, from other members and from the peers of the node.</summary>
    private readonly Dictionary<string, (DateTime Seen, int Failed, bool Fixed)> _book = [];
    private readonly string _me = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), _bookFile;
    private const int MaxOut = 8, BookSize = 1000;
    private readonly HashSet<string> _self = [];
    /// <summary>Members of other pools, not worth another try for a while.</summary>
    private readonly Dictionary<string, DateTime> _others = [];
    private readonly PoolBoard? _board;
    /// <summary>What members greet each other with: the network, and the pool when it is not the open one.</summary>
    private string Realm => Rules.Tag.Length == 0 ? _net.Hrp : $"{_net.Hrp}/{Rules.Tag}";
    private readonly System.Net.Sockets.TcpListener? _listener;
    /// <summary>The Tor SOCKS proxy as host:port, or null.</summary>
    private readonly string? _proxy;
    private readonly List<Task> _tasks = [];

    public PoolRules Rules => _chain.Rules;
    public int Port { get; }
    /// <summary>Called with a share that is also a Bitgem block, and what it pays to the address of this member.</summary>
    public event Action<Share, long>? PoolBlock;
    public event Action? TipChanged;
    /// <summary>A phone that has no node joined, or one sent the nonce of a share it found.</summary>
    public event Action<LightMember>? LightJoined;
    public event Action<LightMember, string, uint, byte[]>? LightFound;
    /// <summary>Wrong answers of a phone after which this member leaves it.</summary>
    private const int MaxWrong = 5;

    /// <summary>A light member: a phone without a node. This member makes its work from its own node and the share chain,
    /// with the reward of the share paid to the phone's address, and passes the shares it finds on.</summary>
    public sealed class LightMember
    {
        internal Peer Peer { get; init; } = null!;
        public string Address { get; init; } = "";
        internal double FoundAt;
        private int _wrong;
        /// <summary>It sent something that is no share. Checking that costs a RandomX hash, so not for ever.</summary>
        internal void Wrong() { if (++_wrong >= MaxWrong) Peer.Close(); }
        public string Name => Peer.Name;
        public void Send(object message) => Peer.Send(message);
    }

    private int Taken { get { lock (_peers) return _peers.Count(p => p.Ready || p.Light is not null); } }
    public LightMember[] Lights { get { lock (_peers) return [.. _peers.Where(p => p.Light is not null).Select(p => p.Light!)]; } }
    public string MyAddress { get; set; } = "";
    /// <summary>The fee of the pool is of this computer too.</summary>
    public bool MyFee { get; set; }
    /// <summary>Members that answered, as host:port.</summary>
    public string[] KnownHosts { get { lock (_book) return [.. _book.Where(b => b.Value.Failed == 0).OrderByDescending(b => b.Value.Seen).Take(20).Select(b => b.Key)]; } }

    public PoolService(Network net, PoolRules rules, Node node, string engineProgram, string folder, BigInteger easiest, Action<string, bool> log, System.Net.IPAddress bind, int port, IEnumerable<string> peers, string? proxy = null, PoolBoard? board = null)
    {
        _board = board;
        var own = rules.Tag.Length == 0 ? "" : "-" + rules.Tag[..8];
        (_net, _node, _easiest, _log) = (net, node, easiest, log);
        _chain = new(net, rules);
        _file = Path.Combine(folder, $"pool-shares{own}.json");
        _bookFile = Path.Combine(folder, $"pool-peers{own}.json");
        LoadBook();
        foreach (var p in peers) _book[p] = (DateTime.UtcNow, 0, true);
        _checker = new MiningEngine(engineProgram, 1, light: true);
        Load();
        // Through Tor this member only connects out, so that no other member learns its internet address.
        _proxy = proxy;
        if (proxy is not null) { _log("Mining together through Tor · other members cannot connect to this one", false); return; }
        try
        {
            _listener = new(bind, port);
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        }
        catch (System.Net.Sockets.SocketException) { _listener = null; _log($"Port {port} is taken, other members cannot connect to this one", false); }
    }

    public void Begin()
    {
        _tasks.Add(Task.Run(ProcessAsync));
        if (_listener is not null) _tasks.Add(Task.Run(AcceptAsync));
        _tasks.Add(Task.Run(ConnectAsync));
    }

    // ---- What the miner and the window need ----

    public int Peers { get { lock (_peers) return _peers.Count(p => p.Ready); } }
    public long Height { get { lock (_lock) return _chain.Tip?.Height ?? -1; } }
    public string TipId { get { lock (_lock) return _chain.Tip?.Share.Id ?? ""; } }
    public bool Synced { get { lock (_lock) return _chain.Tip is null || _chain.Complete(_chain.Tip); } }

    /// <summary>The outputs of a new share on the tip that pays <paramref name="address"/>, or null while the share chain is not complete here.</summary>
    public (ShareInfo Info, List<(long Value, byte[] Script)> Outputs, uint Time)? Plan(string address, long reward) => PlanOn(address, reward) is { } p ? (p.Info, p.Outputs, p.Time) : null;

    /// <summary>The outputs of a planned share once more, so that nobody needs to keep them.</summary>
    public List<(long Value, byte[] Script)> Again(ShareNode? parent, ShareInfo info, long reward) { lock (_lock) return _chain.Payments(parent, info, reward); }

    public (ShareNode? Parent, ShareInfo Info, List<(long Value, byte[] Script)> Outputs, uint Time)? PlanOn(string address, long reward)
    {
        lock (_lock)
        {
            var tip = _chain.Tip;
            if (tip is not null && !_chain.Complete(tip)) return null;
            var info = new ShareInfo(tip?.Share.Id ?? "", _chain.UncleChoice(tip), address, (tip?.Height ?? -1) + 1, _chain.NextTarget(tip));
            var time = (uint)Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), _chain.MedianTime(tip) + 1);
            return (tip, info, _chain.Payments(tip, info, reward), time);
        }
    }

    /// <summary>A share that this computer found. Its work is known already.</summary>
    public void Found(Share share, BigInteger commitment) => _incoming.Writer.TryWrite((share, null, false, commitment));

    /// <summary>Speed of the whole pool, from the last shares.</summary>
    public double Speed
    {
        get
        {
            lock (_lock)
            {
                // The last 10 minutes, so that a member who just joined counts within a minute or so.
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), from = now - 600;
                var list = _chain.Chain(120).TakeWhile(n => n.Share.Time >= from).ToList();
                if (list.Count == 0) return 0;
                var work = list.Aggregate(BigInteger.Zero, (a, n) => a + ShareNode.Work(n.Info.Target));
                return (double)work / Math.Max(60, now - list[^1].Share.Time);
            }
        }
    }

    /// <summary>How many other addresses have shares in the window, so are paid by the next pool block.</summary>
    public int OthersPaid(string address, string? own = null)
    {
        lock (_lock)
        {
            if (_chain.Tip is not { } tip) return 0;
            return _chain.Weights(tip.Parent, tip.Info).Count(x => x.Address != address && x.Address != own && !x.Weight.IsZero);
        }
    }

    /// <summary>The part of the next pool block that goes to <paramref name="address"/>, from 0 to 1.</summary>
    public double PartOf(string address)
    {
        lock (_lock)
        {
            if (_chain.Tip is not { } tip) return 0;
            var w = _chain.Weights(tip.Parent, tip.Info);
            var all = w.Aggregate(BigInteger.Zero, (a, x) => a + x.Weight);
            var fee = Rules.Fee / 100.0;
            return all.IsZero ? 0 : (double)(w.FirstOrDefault(x => x.Address == address).Weight * 1_000_000 / all) / 1_000_000 * (1 - fee) + (MyFee && address == MyAddress ? fee : 0);
        }
    }

    /// <summary>The same for everybody at once.</summary>
    public Dictionary<string, double> Parts()
    {
        lock (_lock)
        {
            if (_chain.Tip is not { } tip) return [];
            var w = _chain.Weights(tip.Parent, tip.Info);
            var all = (double)w.Aggregate(BigInteger.Zero, (a, x) => a + x.Weight);
            return w.ToDictionary(x => x.Address, x => (double)x.Weight / all * (1 - Rules.Fee / 100.0));
        }
    }

    /// <summary>Shares of <paramref name="address"/> in the window, the newest first. Uncle: it counts 80%.</summary>
    public List<(long Height, uint Time, bool Uncle)> SharesOf(string address)
    {
        lock (_lock)
        {
            var list = new List<(long, uint, bool)>();
            foreach (var n in _chain.Chain(_chain.Rules.Window))
            {
                if (n.Info.Address == address) list.Add((n.Height, n.Share.Time, false));
                foreach (var u in n.Info.Uncles) if (_chain.Get(u) is { } x && x.Info.Address == address) list.Add((x.Height, x.Share.Time, true));
            }
            return list;
        }
    }

    // ---- Checking ----

    private async Task ProcessAsync()
    {
        await foreach (var (share, from, history, own) in _incoming.Reader.ReadAllAsync(_stop.Token))
        {
            try { await TakeAsync(share, from, history, own); }
            catch (Exception e) when (e is HttpRequestException or IOException or RpcException or FormatException or WalletException) { }
        }
    }

    private async Task TakeAsync(Share share, Peer? from, bool history, BigInteger? own)
    {
        var id = share.Id;
        string? missing;
        lock (_lock)
        {
            if (_chain.Has(id)) return;
            missing = share.Info.Previous.Length > 0 && !_chain.Has(share.Info.Previous) && !history ? share.Info.Previous : share.Info.Uncles.FirstOrDefault(u => !_chain.Has(u) && !history);
            if (missing is not null)
            {
                if (_waiting.Values.Sum(l => l.Count) < 2000) (_waiting.TryGetValue(missing, out var l) ? l : _waiting[missing] = []).Add((share, from));
            }
        }
        if (missing is not null) { from?.Send(new { t = "get", id = missing, n = Batch }); return; }

        string? wrong;
        lock (_lock) wrong = _chain.Check(share, DateTime.UtcNow, history);
        if (wrong is null && own is null)
        {
            var (right, commitment) = await _checker.VerifyAsync(share.Header, _stop.Token);
            if (!right || commitment > share.Info.Target) wrong = "its proof of work is not right";
            else own = commitment;
        }
        // A live share must build on a block that this node knows.
        if (wrong is null && !history && share.Time > DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120)
        {
            try { if ((await _node.CallAsync("getblockheader", share.MainPrevious)).GetProperty("confirmations").GetInt32() < 1) wrong = "it builds on an old Bitgem block"; }
            catch (RpcException) { wrong = "it builds on a Bitgem block that this node does not know"; }
        }
        // While this member stops, the checker is closed and every check fails: that says nothing about the share.
        if (_stop.IsCancellationRequested) return;
        if (wrong is not null)
        {
            if (from is not null) { _log($"Refused a share from {from.Name}: {wrong}", false); if (wrong.Contains("proof of work") || wrong.Contains("pay")) from.Close(); }
            return;
        }

        bool tip;
        List<(Share, Peer?)>? next;
        lock (_lock)
        {
            tip = _chain.Add(share, own!.Value);
            _waiting.Remove(id, out next);
        }
        if (!history) Broadcast(new { t = "share", s = share.ToWire() }, from);
        var main = BigInteger.Min(share.MainTarget, _easiest);
        if (own.Value <= main && !history)
        {
            string[] me = MyFee && Rules.FeeTo != MyAddress ? [MyAddress, Rules.FeeTo] : [MyAddress];
            var scripts = me.Where(a => a.Length > 0).Select(a => BlockDraft.PayTo(a, _net)).ToList();
            var mine = share.Outputs().Where(o => scripts.Any(s => o.Script.AsSpan().SequenceEqual(s))).Sum(o => o.Value);
            PoolBlock?.Invoke(share, mine);
        }
        if (tip) TipChanged?.Invoke();
        foreach (var (s, p) in next ?? []) await TakeAsync(s, p, false, null);
    }

    // ---- Connections ----

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { Add(new Peer(this, await _listener!.AcceptTcpClientAsync(_stop.Token), null)); }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException) { await Task.Delay(500, _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ConnectAsync()
    {
        double nodeAt = double.MinValue, askAt = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!_stop.IsCancellationRequested)
        {
            if (_board is not null && Rules.Tag.Length > 0) foreach (var h in _board.HostsOf(Rules.Tag)) Learn(h, false);
            // Members are often Bitgem nodes too. The practice network has no connections between computers.
            if (!_net.Practice && Rules.Tag.Length == 0 && clock.Elapsed.TotalSeconds - nodeAt > (Peers > 0 ? 60 : 10)) // sooner while alone: a node that just started has no peers yet
            {
                nodeAt = clock.Elapsed.TotalSeconds;
                try
                {
                    foreach (var n in (await _node.CallAsync("getpeerinfo")).EnumerateArray())
                    {
                        var addr = n.GetProperty("addr").GetString() ?? "";
                        if (System.Net.IPEndPoint.TryParse(addr, out var ep)) Learn(Key(ep.Address, PoolRules.PortOf(_net)), false);
                        else await LearnNameAsync(addr);
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException or RpcException or UnauthorizedAccessException) { }
            }
            // Now and then, ask the others whom they know.
            if (clock.Elapsed.TotalSeconds - askAt > 120) { askAt = clock.Elapsed.TotalSeconds; Broadcast(new { t = "getpeers" }, null); }

            string[] wanted;
            lock (_peers)
            {
                int outgoing = _peers.Count(p => p.Outgoing);
                lock (_book) wanted = [.. _book.Where(b => (b.Value.Failed < 3 || b.Value.Fixed) && !_peers.Any(p => p.Address == b.Key)).OrderByDescending(b => b.Value.Fixed).ThenByDescending(b => b.Value.Seen).Take(Math.Max(0, MaxOut - outgoing)).Select(b => b.Key)];
            }
            await Task.WhenAll(wanted.Select(TryAsync));
            try { await Task.Delay(3000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The node names a peer from its settings by host name, such as main.bitgem.org, with or without a port, and not by its address.</summary>
    private async Task LearnNameAsync(string addr)
    {
        int at = addr.LastIndexOf(':');
        var host = at < 0 ? addr : addr[..at];
        if (Uri.CheckHostName(host) != UriHostNameType.Dns) return;
        int port = PoolRules.PortOf(_net);
        // Through Tor the name is looked up at the exit. A lookup from here would show what this computer does.
        if (_proxy is not null)
        {
            var name = $"{host}:{port}";
            if (host != _net.MeetingPoint) return;
            lock (_book) if (!_self.Contains(name) && !(_others.TryGetValue(name, out var other) && DateTime.UtcNow - other < TimeSpan.FromMinutes(10))) _book.TryAdd(name, (DateTime.MinValue, 0, false));
            return;
        }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(5000);
            var all = await System.Net.Dns.GetHostAddressesAsync(host, limit.Token);
            var v4 = all.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToArray();
            foreach (var ip in (v4.Length > 0 ? v4 : all).Take(4)) Learn(Key(ip, port), false);
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { }
    }

    private async Task TryAsync(string address)
    {
        int at = address.LastIndexOf(':');
        if (at < 1 || !int.TryParse(address[(at + 1)..], out _)) { lock (_book) _book.Remove(address); return; }
        var client = new System.Net.Sockets.TcpClient();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(3000);
            if (_proxy is not null) limit.CancelAfter(20000); // Tor needs longer
            await DialAsync(client, address, _proxy, limit.Token);
            lock (_book) if (_book.TryGetValue(address, out var b)) _book[address] = (DateTime.UtcNow, 0, b.Fixed);
            Add(new Peer(this, client, address) { Outgoing = true });
        }
        catch (Exception e) when (!_stop.IsCancellationRequested)
        {
            client.Dispose();
            bool tell = false;
            lock (_book) if (_book.TryGetValue(address, out var b)) { tell = b.Fixed && b.Failed == 0; if (b.Failed >= 2 && !b.Fixed) _book.Remove(address); else _book[address] = (b.Seen, b.Failed + 1, b.Fixed); }
            // A member from the settings is tried again and again, so its first failure is worth a line.
            if (tell) _log($"Could not reach the pool member {address}{(_proxy is null ? "" : " through Tor")}: {(e is OperationCanceledException ? "no answer" : e.Message)}", false);
        }
        catch (Exception) { client.Dispose(); }
    }

    /// <summary>Connects to host:port, through the Tor proxy when there is one.</summary>
    internal static async Task<System.Net.Sockets.TcpClient> DialAsync(string address, string? proxy, CancellationToken stop)
    {
        var client = new System.Net.Sockets.TcpClient();
        try { await DialAsync(client, address, proxy, stop); return client; }
        catch (Exception) { client.Dispose(); throw; }
    }

    private static async Task DialAsync(System.Net.Sockets.TcpClient client, string address, string? proxy, CancellationToken stop)
    {
        int at = address.LastIndexOf(':');
        if (at < 1 || !int.TryParse(address[(at + 1)..], out var port)) throw new FormatException("Not host:port");
        if (proxy is null) { await client.ConnectAsync(address[..at].Trim('[', ']'), port, stop); return; }
        int pa = proxy.LastIndexOf(':');
        await client.ConnectAsync(proxy[..pa], int.Parse(proxy[(pa + 1)..]), stop);
        await Socks5Async(client.GetStream(), address[..at].Trim('[', ']'), port, stop);
    }

    /// <summary>Asks the SOCKS5 proxy (Tor) for a connection to host:port, without a password. Throws IOException when it says no.</summary>
    private static async Task Socks5Async(System.Net.Sockets.NetworkStream s, string host, int port, CancellationToken stop)
    {
        async Task<byte[]> Read(int n) { var b = new byte[n]; await s.ReadExactlyAsync(b, stop); return b; }
        await s.WriteAsync(new byte[] { 5, 1, 0 }, stop);
        if (await Read(2) is not [5, 0]) throw new IOException("The Tor proxy refused");
        var name = System.Text.Encoding.ASCII.GetBytes(host);
        if (name.Length is 0 or > 255) throw new IOException("Bad host");
        await s.WriteAsync((byte[])[5, 1, 0, 3, (byte)name.Length, .. name, (byte)(port >> 8), (byte)port], stop);
        var head = await Read(4);
        if (head[0] != 5 || head[1] != 0) throw new IOException("Tor could not reach the member");
        int rest = head[3] switch { 1 => 4, 4 => 16, 3 => (await Read(1))[0], _ => throw new IOException("Bad answer from Tor") };
        await Read(rest + 2);
    }

    public static string Key(System.Net.IPAddress ip, int port) => new System.Net.IPEndPoint(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip, port).ToString();

    /// <summary>Whether a member that somebody else names may be tried: on the real networks only public internet addresses.</summary>
    public static bool Acceptable(string address, Network net)
    {
        if (!System.Net.IPEndPoint.TryParse(address, out var ep) || ep.Port is < 1 or > 65535) return false;
        if (net.Practice) return true;
        var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any)) return false;
        var b = ip.GetAddressBytes();
        // The test network may also be tried on the computers of one home or office.
        bool lan = net == Network.Test;
        if (b.Length == 4) return !(b[0] == 0 || b[0] >= 224 || b[0] == 169 && b[1] == 254 || !lan && (b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] < 32 || b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] >= 64 && b[1] < 128));
        return !(ip.IsIPv6Multicast || !lan && (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xfe) == 0xfc));
    }

    /// <summary>Remembers a member to try. <paramref name="seen"/>: it answered just now.</summary>
    private bool Learn(string address, bool seen)
    {
        if (!Acceptable(address, _net)) return false;
        lock (_book)
        {
            if (_self.Contains(address) || !seen && _others.TryGetValue(address, out var other) && DateTime.UtcNow - other < TimeSpan.FromMinutes(10)) return false;
            if (_book.TryGetValue(address, out var b)) { if (seen) _book[address] = (DateTime.UtcNow, 0, b.Fixed); return false; }
            if (_book.Count >= BookSize) _book.Remove(_book.Where(x => !x.Value.Fixed).MinBy(x => x.Value.Seen).Key);
            _book[address] = (seen ? DateTime.UtcNow : DateTime.MinValue, 0, false);
            return true;
        }
    }

    private void Add(Peer p)
    {
        lock (_peers)
        {
            // Members and phones share the places. Those that did not speak yet have a few of their own, so that they cannot take all.
            if (!p.Outgoing && _peers.Count(o => !o.Ready && o.Light is null) >= MaxNew) { p.Close(); return; }
            _peers.Add(p);
        }
        p.Start();
        p.Send(Hello());
    }

    private object Hello() => new { t = "hello", v = 1, net = Realm, tip = TipId, port = _listener is null ? 0 : Port, me = _me };

    private void Gone(Peer p)
    {
        bool was;
        lock (_peers) was = _peers.Remove(p);
        // It closed without a greeting: a member of another pool, or a program that does not know this one.
        if (was && p is { Outgoing: true, Ready: false, Quiet: false, Address: { } at } && !_stop.IsCancellationRequested) NotOurs(at);
        if (was && p.Ready && !p.Quiet) _log($"A pool member left ({p.Name})", false);
        if (was && p.Light is not null) _log($"A phone left ({p.Name})", false);
    }

    private void NotOurs(string address)
    {
        lock (_book)
        {
            if (!_book.TryGetValue(address, out var b) || b.Fixed) return;
            _book.Remove(address);
            if (_others.Count > BookSize) _others.Clear();
            _others[address] = DateTime.UtcNow;
        }
    }

    /// <summary>A member of any pool asks for the pools that are open.</summary>
    private async Task BoardAsync(Peer p, JsonElement ask)
    {
        try { p.Send(await _board!.AskedAsync(ask, p.Remote, ReachAsync)); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException or HttpRequestException or IOException or RpcException or UnauthorizedAccessException or OperationCanceledException) { p.Close(); }
    }

    /// <summary>Whether a computer that connected here can be connected to as well.</summary>
    private async Task<bool> ReachAsync(string host, int port)
    {
        using var client = new System.Net.Sockets.TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(3000);
        try { await client.ConnectAsync(host, port, limit.Token); return true; }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException) { return false; }
    }

    private void Broadcast(object message, Peer? except)
    {
        Peer[] all;
        lock (_peers) all = [.. _peers.Where(p => p != except && p.Ready)];
        // Written once: a share of a large pool is long, and it goes to everybody.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        foreach (var p in all) p.Send(bytes);
    }

    private void Received(Peer p, JsonElement m)
    {
        switch (m.GetProperty("t").GetString())
        {
            case "board":
                if (_board is null || p.Ready || p.Light is not null || p.Asked || m.GetProperty("net").GetString() != _net.Hrp) { p.Close(); return; }
                (p.Asked, p.Quiet) = (true, true);
                if (!p.Outgoing && p.Remote is { } asker) _board.Reached(asker);
                _ = BoardAsync(p, m.Clone());
                break;
            case "light":
                if (p.Light is not null || p.Ready || m.GetProperty("net").GetString() != _net.Hrp) { p.Close(); return; }
                var pay = m.GetProperty("address").GetString() ?? "";
                try { Bech32m.Decode(pay, _net); } catch (WalletException) { p.Last(new { t = "refused", why = "not a GEM address of this network" }); return; }
                if (Taken >= MaxPeers) { p.Last(new { t = "refused", why = "this member helps enough miners" }); return; }
                p.Light = new LightMember { Peer = p, Address = pay };
                _log($"A phone joined as a light member ({p.Name})", false);
                LightJoined?.Invoke(p.Light);
                break;
            case "found":
                if (p.Light is not { } light) return;
                // One check of RandomX per share, at most a few a second.
                var at = Environment.TickCount64 / 1000.0;
                if (at - light.FoundAt < 0.5) return;
                light.FoundAt = at;
                var rx = Convert.FromHexString(m.GetProperty("randomx").GetString() ?? "");
                if (rx.Length != 32) return;
                LightFound?.Invoke(light, m.GetProperty("id").GetString() ?? "", m.GetProperty("nonce").GetUInt32(), rx);
                break;
            case "hello":
                if (m.GetProperty("net").GetString() != Realm) { if (p.Outgoing && p.Address is { } wrong) NotOurs(wrong); p.Quiet = true; p.Close(); return; }
                var me = m.TryGetProperty("me", out var x) ? x.GetString() ?? "" : "";
                // Connected to itself, or a second connection to the same member.
                if (me == _me) { if (p.Address is { } self) lock (_book) { _book.Remove(self); _self.Add(self); } p.Close(); return; }
                // Both sides keep the same one of two connections: the one opened by the side with the smaller id.
                Peer? twin;
                lock (_peers) twin = _peers.FirstOrDefault(o => o != p && o.Ready && o.Me == me);
                if (twin is not null)
                {
                    bool keepNew = p.Outgoing == string.CompareOrdinal(_me, me) < 0;
                    var extra = keepNew ? twin : p;
                    extra.Quiet = true;
                    // One member under two addresses, such as its name and its number: one of them is enough for a while.
                    if (p.Outgoing && twin.Outgoing && extra.Address is { } alias && twin.Address != p.Address) NotOurs(alias);
                    extra.Close();
                    if (!keepNew) return;
                }
                p.Me = me;
                if (!p.Outgoing && p.Remote is { } from) _board?.Reached(from);
                if (!p.Outgoing && m.TryGetProperty("port", out var port) && port.GetInt32() is > 0 and < 65536 && p.Remote is { } ip)
                {
                    p.Address = Key(ip, port.GetInt32());
                    Learn(p.Address, true);
                }
                if (!p.Ready && !p.Outgoing && Taken >= MaxPeers) { p.Quiet = true; p.Close(); return; }
                if (!p.Ready) { p.Ready = true; _log($"Connected to a pool member ({p.Name}) · {Peers} in all", false); p.Send(new { t = "getpeers" }); }
                var tip = m.GetProperty("tip").GetString() ?? "";
                lock (_lock) if (tip.Length > 0 && !_chain.Has(tip)) p.Send(new { t = "get", id = tip, n = Batch });
                break;
            case "share":
                _incoming.Writer.TryWrite((Share.FromWire(m.GetProperty("s").Deserialize<Share.Wire>()!), p, false, null));
                break;
            case "get":
                Answer(p, m.GetProperty("id").GetString() ?? "", Math.Clamp(m.GetProperty("n").GetInt32(), 1, Batch));
                break;
            case "getpeers":
                string[] list;
                lock (_book) list = [.. _book.Where(b => b.Value.Failed == 0 && b.Key != p.Address).OrderByDescending(b => b.Value.Seen).Take(50).Select(b => b.Key)];
                p.Send(new { t = "peers", list });
                break;
            case "peers":
                int added = m.GetProperty("list").EnumerateArray().Take(100).Count(a => Learn(a.GetString() ?? "", false));
                if (added > 0) _log($"Heard of {added} more pool member{(added == 1 ? "" : "s")} from {p.Name}", false);
                break;
            case "shares":
                Sync(p, [.. m.GetProperty("list").EnumerateArray().Select(x => Share.FromWire(x.Deserialize<Share.Wire>()!))]);
                break;
        }
    }

    /// <summary>Shares from <paramref name="id"/> back, with their uncles, the oldest first.</summary>
    private void Answer(Peer p, string id, int n)
    {
        var list = new List<Share.Wire>();
        lock (_lock)
        {
            var seen = new HashSet<string>();
            long size = 0;
            for (var node = _chain.Get(id); node is not null && list.Count < n && size < MaxLine / 3; node = node.Parent)
            {
                foreach (var u in node.Info.Uncles.Select(_chain.Get).Where(u => u is not null)) if (seen.Add(u!.Share.Id)) list.Add(u.Share.ToWire());
                if (seen.Add(node.Share.Id)) list.Add(node.Share.ToWire());
                size += node.Share.Coinbase.Length * 2 + 600;
            }
        }
        list.Reverse();
        p.Send(new { t = "shares", list });
    }

    /// <summary>A batch of older shares. A joining member collects about two windows before it checks them, the oldest first.</summary>
    private void Sync(Peer p, List<Share> batch)
    {
        if (batch.Count == 0) return;
        List<Share>? ready = null;
        string? more = null;
        lock (_lock)
        {
            p.Collected.InsertRange(0, batch);
            var oldest = p.Collected[0];
            int depth = (int)Math.Min(int.MaxValue, p.Collected.Count);
            bool reached = oldest.Info.Previous.Length == 0 || _chain.Has(oldest.Info.Previous) || depth >= 2 * _chain.Rules.Window + PoolRules.UncleDepth + 2;
            if (reached) { ready = [.. p.Collected]; p.Collected.Clear(); }
            else more = oldest.Info.Previous;
        }
        if (more is not null) { p.Send(new { t = "get", id = more, n = Batch }); return; }
        // An uncle comes behind the share that takes it in, but it must be known before that share is checked. It is always lower.
        foreach (var s in ready!.OrderBy(s => s.Info.Height)) _incoming.Writer.TryWrite((s, p, true, null));
    }

    /// <summary>One other member.</summary>
    internal sealed class Peer(PoolService pool, System.Net.Sockets.TcpClient client, string? address)
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly System.Net.Sockets.NetworkStream _stream = client.GetStream();
        /// <summary>Where the member can be reached; for one that connected here, its address with the port that it named.</summary>
        public string? Address { get; set; } = address;
        /// <summary>Read once: a closed connection does not know it any more, and the name is still needed then.</summary>
        private readonly System.Net.IPEndPoint? _end = client.Client.RemoteEndPoint as System.Net.IPEndPoint;
        public string Name => Address ?? _end?.ToString() ?? "?";
        public System.Net.IPAddress? Remote => _end?.Address;
        public bool Outgoing { get; init; }
        public string Me { get; set; } = "";
        /// <summary>Closed as a second connection to the same member: not worth a line in the log.</summary>
        public bool Quiet { get; set; }
        public bool Ready { get; set; }
        /// <summary>It only asked for the list of pools.</summary>
        public bool Asked { get; set; }
        public LightMember? Light { get; set; }
        public List<Share> Collected { get; } = [];

        public void Start() => _ = Task.Run(ReadAsync);

        private async Task ReadAsync()
        {
            var buffer = new byte[1 << 16];
            var line = new MemoryStream();
            try
            {
                while (true)
                {
                    int n = await _stream.ReadAsync(buffer, pool._stop.Token);
                    if (n == 0) break;
                    int start = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (buffer[i] != '\n') continue;
                        line.Write(buffer, start, i - start);
                        start = i + 1;
                        var bytes = line.ToArray();
                        line.SetLength(0);
                        using var doc = JsonDocument.Parse(bytes);
                        pool.Received(this, doc.RootElement);
                    }
                    line.Write(buffer, start, n - start);
                    if (line.Length > MaxLine) break;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException or OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
            Close();
        }

        /// <summary>Bytes that wait for this member. One that does not read them must not fill the memory here.</summary>
        private long _queued;
        private const long MaxQueued = 48 << 20;

        public void Send(object message) => Send(JsonSerializer.SerializeToUtf8Bytes(message));
        public void Send(byte[] bytes) => _ = SendAsync(bytes);
        /// <summary>Sends this and then closes.</summary>
        public void Last(object message) => _ = Task.Run(async () => { await SendAsync(JsonSerializer.SerializeToUtf8Bytes(message)); Close(); });

        private Task SendAsync(byte[] bytes)
        {
            if (Interlocked.Add(ref _queued, bytes.Length) > MaxQueued && bytes.Length < MaxQueued) { Close(); return Task.CompletedTask; }
            return Task.Run(async () =>
            {
                await _write.WaitAsync();
                try { await _stream.WriteAsync(bytes); _stream.WriteByte((byte)'\n'); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { Close(); }
                finally { _write.Release(); Interlocked.Add(ref _queued, -bytes.Length); }
            });
        }

        public void Close() { client.Dispose(); pool.Gone(this); }
    }

    // ---- Saving ----

    private sealed record Saved(Share.Wire S, string C);

    private sealed record Known(string Address, DateTime Seen);

    private void LoadBook()
    {
        try { foreach (var k in JsonSerializer.Deserialize<List<Known>>(File.ReadAllText(_bookFile)) ?? []) if (Acceptable(k.Address, _net)) _book[k.Address] = (k.Seen, 0, false); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_file)) return;
            foreach (var line in File.ReadLines(_file))
            {
                var s = JsonSerializer.Deserialize<Saved>(line)!;
                _chain.Add(Share.FromWire(s.S), BlockDraft.Number(s.C));
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or UnauthorizedAccessException) { }
    }

    private void Save()
    {
        try
        {
            List<string> lines;
            lock (_lock) lines = [.. _chain.All().Select(n => JsonSerializer.Serialize(new Saved(n.Share.ToWire(), n.Commitment.ToString("x"))))];
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllLines(_file + ".new", lines);
            File.Move(_file + ".new", _file, true);
            List<Known> book;
            lock (_book) book = [.. _book.Where(b => b.Value.Failed == 0 && !b.Value.Fixed && b.Value.Seen > DateTime.MinValue).OrderByDescending(b => b.Value.Seen).Take(200).Select(b => new Known(b.Key, b.Value.Seen))];
            File.WriteAllText(_bookFile, JsonSerializer.Serialize(book));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Stop();
        Peer[] all;
        lock (_peers) all = [.. _peers];
        foreach (var p in all) p.Close();
        try { Task.WaitAll([.. _tasks], 2000); } catch (AggregateException) { }
        Save();
        _checker.Dispose();
        _stop.Dispose();
    }
}
