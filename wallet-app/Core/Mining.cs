// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>A block that only needs a proof of work.</summary>
public sealed class BlockDraft
{
    public required byte[] Header { get; init; }
    /// <summary>The number of transactions and the coinbase; the others are in <see cref="Rest"/>.</summary>
    public required byte[] First { get; init; }
    public required BlockRest Rest { get; init; }
    public required BigInteger Target { get; init; }
    public required string Previous { get; init; }
    public required int Height { get; init; }
    public required long Reward { get; init; }
    /// <summary>The coinbase without witness, and the hashes that lead from it to the merkle root.</summary>
    /// <summary>The part of the reward that goes to the validator of this computer, to show that it mines.</summary>
    public long Proof { get; set; }
    public required byte[] Coinbase { get; init; }
    public List<byte[]> Branch => Rest.Branch;
    /// <summary>For mining together: what the share chain needs to know of this block.</summary>
    public ShareInfo? Info { get; set; }

    public static byte[] PayTo(byte[] keyHash) => [0x52, 32, .. keyHash];
    /// <summary>The output script of an address, of a vault too: the bond of a validator may belong to one, and mining has to pay it now and then.</summary>
    public static byte[] PayTo(string address, Network net) => Bech32m.Read(address, net) is var to && to.Vault ? [0x55, 32, .. to.Hash] : PayTo(to.Hash);

    /// <summary>Made from the answer of getblocktemplate. It pays everything to one address and carries no mark of this program.</summary>
    public static BlockDraft From(JsonElement t, byte[] keyHash) => From(t, r => [(r, PayTo(keyHash))]);

    /// <summary>With the outputs that <paramref name="pay"/> makes of the reward, and a time of its own when it is given.</summary>
    public static BlockDraft From(JsonElement t, Func<long, List<(long Value, byte[] Script)>> pay, uint? time = null, BlockRest? rest = null, byte[]? random = null)
    {
        int height = t.GetProperty("height").GetInt32();
        long reward = t.GetProperty("coinbasevalue").GetInt64();
        random ??= RandomNumberGenerator.GetBytes(8);
        byte[] script = [.. ScriptNumber(height), (byte)random.Length, .. random];
        var paid = pay(reward);
        using var written = new MemoryStream();
        foreach (var o in paid) { written.Write(Int64(o.Value)); written.Write(Size(o.Script.Length)); written.Write(o.Script); }
        var outputs = written.ToArray();
        int count = paid.Count;
        // Once a month the block must commit to the balances before it (the node's bitgem/consensus/balances.h).
        if (t.TryGetProperty("balance_commitment", out var b)) { var s = Convert.FromHexString(b.GetString()!); outputs = [.. outputs, .. Int64(0), .. Size(s.Length), .. s]; count++; }
        var witness = t.TryGetProperty("default_witness_commitment", out var c);
        if (witness) { var s = Convert.FromHexString(c.GetString()!); outputs = [.. outputs, .. Int64(0), (byte)s.Length, .. s]; count++; }
        byte[] input = [1, .. new byte[32], 0xff, 0xff, 0xff, 0xff, (byte)script.Length, .. script, 0xfe, 0xff, 0xff, 0xff];
        byte[] body = [.. input, .. Size(count), .. outputs], lockTime = Int32(height - 1);
        byte[] coinbase = [2, 0, 0, 0, .. body, .. lockTime];
        byte[] full = witness ? [2, 0, 0, 0, 0, 1, .. body, 1, 32, .. new byte[32], .. lockTime] : coinbase;

        rest ??= BlockRest.From(t);
        var root = rest.Branch.Aggregate(Twice(coinbase), (h, b) => Twice([.. h, .. b]));

        var previous = t.GetProperty("previousblockhash").GetString()!;
        return new BlockDraft
        {
            // The 112 bytes RandomX works on: the Bitcoin-style 80 bytes and the root of the account state.
            Header = [.. Int32(t.GetProperty("version").GetInt32()), .. Reversed(previous), .. root, .. Int32((int)(time ?? t.GetProperty("curtime").GetUInt32())), .. Reversed(t.GetProperty("bits").GetString()!), .. new byte[4], .. Reversed(t.GetProperty("stateroot").GetString()!)],
            Coinbase = coinbase,
            First = [.. Size(rest.Count + 1), .. full],
            Rest = rest,
            Target = Number(t.GetProperty("target").GetString()!),
            Previous = previous,
            Height = height,
            Reward = reward,
        };
    }

    /// <summary>The whole header of 144 bytes: the 112 bytes with the nonce, then the RandomX hash.</summary>
    public byte[] HeaderWith(uint nonce, byte[] randomX) => [.. Header[..76], .. Int32((int)nonce), .. Header[80..112], .. randomX];

    public (string Hex, string Hash) Finish(uint nonce, byte[] randomX)
    {
        var header = HeaderWith(nonce, randomX);
        return (Convert.ToHexStringLower([.. header, .. First, .. Rest.Data]), Convert.ToHexStringLower([.. Twice(header).Reverse()]));
    }

    public static BigInteger Number(string hex) => BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    internal static byte[] Twice(byte[] b) => SHA256.HashData(SHA256.HashData(b));
    internal static byte[] Reversed(string hex) => [.. Convert.FromHexString(hex).Reverse()];
    internal static byte[] Int32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
    internal static byte[] Int64(long v) { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); return b; }
    internal static byte[] Size(int n) => n < 253 ? [(byte)n] : n <= 0xffff ? [253, (byte)n, (byte)(n >> 8)] : [254, .. Int32(n)];

    /// <summary>A number the way scripts write it.</summary>
    private static byte[] ScriptNumber(int n)
    {
        if (n <= 16) return n == 0 ? [0] : [(byte)(0x50 + n)];
        var b = new List<byte>();
        for (; n > 0; n >>= 8) b.Add((byte)n);
        if (b[^1] >= 0x80) b.Add(0);
        return [(byte)b.Count, .. b];
    }
}

/// <summary>The transactions of a block beside its coinbase, and the hashes that lead from the coinbase to the merkle root.
/// They do not depend on the coinbase, so the work of many phones shares them.</summary>
public sealed record BlockRest(int Count, byte[] Data, List<byte[]> Branch)
{
    public static BlockRest From(JsonElement t)
    {
        var others = t.GetProperty("transactions").EnumerateArray().ToList();
        // The first place is for the coinbase: what is above it is not used.
        List<byte[]> tree = [new byte[32], .. others.Select(x => BlockDraft.Reversed(x.GetProperty("txid").GetString()!))];
        List<byte[]> branch = [];
        while (tree.Count > 1) { branch.Add(tree[1]); tree = [.. tree.Chunk(2).Select(p => BlockDraft.Twice([.. p[0], .. p[^1]]))]; }
        using var all = new MemoryStream();
        foreach (var x in others) all.Write(Convert.FromHexString(x.GetProperty("data").GetString()!));
        return new(others.Count, all.ToArray(), branch);
    }
}

/// <summary>The program bitgem-miner, which does the calculating. It takes about 2.3 GB of memory while it runs.</summary>
public sealed class MiningEngine : IDisposable
{
    private readonly Process _process;
    private volatile string? _problem;
    public bool Ready { get; private set; }
    /// <summary>The 2 GB of memory are in large pages, which mines faster. Windows and Linux give them only to who may have them.</summary>
    public bool LargePages { get; private set; }
    public int Percent { get; private set; }
    public long Hashes { get; private set; }
    /// <summary>A nonce that was just tried and the top of its result, only to show the work.</summary>
    public (uint Nonce, string Result)? Sample { get; private set; }
    public string? Problem => _problem ?? (_process.HasExited ? "The mining engine has stopped." : null);
    /// <summary>The id of the job, the nonce and hashRandomX.</summary>
    public readonly ConcurrentQueue<(string Job, uint Nonce, byte[] RandomX, BigInteger Commitment)> Found = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool, BigInteger)>> _checks = new();
    private int _check;
    public event Action? Told;

    /// <param name="light">256 MB and much slower: for checking the work of others, and for tests.</param>
    public MiningEngine(string program, int threads, bool light = false)
    {
        _process = Process.Start(new ProcessStartInfo(program, light ? "--light" : "") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(program)! }) ?? throw new WalletException("The mining engine did not start.");
        _process.OutputDataReceived += (_, e) => { if (e.Data is { } line) Read(line.Split(' ')); };
        _process.BeginOutputReadLine();
        Threads(threads);
    }

    private void Read(string[] p)
    {
        switch (p[0])
        {
            case "prepare": (Ready, Percent) = (false, Math.Max(Percent, int.Parse(p[1]))); return;
            case "pages": LargePages = p[1] == "1"; return;
            case "ready": (Ready, Percent) = (true, 0); break;
            case "hashes": Hashes = long.Parse(p[1]); if (p.Length > 3) Sample = (uint.Parse(p[2]), p[3]); return;
            case "found": Found.Enqueue((p[1], uint.Parse(p[2]), Convert.FromHexString(p[3]), BlockDraft.Number(p[4]))); break;
            case "verified": if (_checks.TryRemove(p[1], out var c)) c.TrySetResult((p[2] == "1", BlockDraft.Number(p[3]))); return;
            case "error": _problem = string.Join(' ', p[1..]); break;
            default: return;
        }
        Told?.Invoke();
    }

    private void Write(string line) { try { _process.StandardInput.WriteLine(line); _process.StandardInput.Flush(); } catch (Exception e) when (e is IOException or InvalidOperationException) { } }
    public void Threads(int n) => Write($"threads {n}");
    /// <summary>How much of its time each thread works, in percent.</summary>
    public void Limit(int percent) => Write($"limit {percent}");
    public void Job(string id, byte[] header, BigInteger target) => Write($"job {id} {Convert.ToHexStringLower(header)} {Convert.ToHexStringLower(target.ToByteArray(true, true)).PadLeft(64, '0')}");
    public void Pause() => Write("pause");

    /// <summary>Recomputes the RandomX hash of a header of 144 bytes: whether it is right, and the value that is compared with a target.</summary>
    public async Task<(bool Right, BigInteger Commitment)> VerifyAsync(byte[] header, CancellationToken stop)
    {
        var id = Interlocked.Increment(ref _check).ToString();
        var done = new TaskCompletionSource<(bool, BigInteger)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks[id] = done;
        Write($"verify {id} {Convert.ToHexStringLower(header)}");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using (limit.Token.Register(() => done.TrySetResult((false, BigInteger.Zero)))) return await done.Task;
    }

    public void Dispose()
    {
        try { _process.StandardInput.Close(); if (!_process.WaitForExit(2000)) _process.Kill(); } catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process.Dispose();
    }
}

public sealed class MinedBlock
{
    public string Hash { get; set; } = "";
    public int Height { get; set; }
    public long Reward { get; set; }
    /// <summary>The network it was found on, "main" or "test"; null in files from before the main network.</summary>
    public string? Net { get; set; }
    /// <summary>-1: another block won. 0: the node does not know it.</summary>
    public int Confirmations { get; set; }
    /// <summary>A block of the pool: Reward is the part of this member.</summary>
    public bool Pool { get; set; }
    /// <summary>The page that it was mined on; null in files from before there were pools of validators.</summary>
    public MineMode? For { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Counts => Confirmations > 0;
}

/// <summary>The pages that mine. Each has its own number of threads. Together: the open pool. Validator: alone, or in the pool of the
/// validator here. Pool: in the pool of another validator.</summary>
public enum MineMode { Alone, Together, Validator, Pool }

/// <summary>What the mining app remembers.</summary>
public sealed class MinerData
{
    public string Address { get; set; } = "";
    /// <summary>The validator address chosen for a new validator, locked against changes by mistake; empty: none yet.</summary>
    public string Redeem { get; set; } = "";
    /// <summary>The address chosen for the daily reward of a new validator; empty: the validator address.</summary>
    public string Reward { get; set; } = "";
    /// <summary>The name chosen for a new validator, and so for its public pool; empty: none yet.</summary>
    public string Name { get; set; } = "";
    /// <summary>The validator address is of a wallet on a phone, which then also makes the validator.</summary>
    public bool Phone { get; set; }
    public int Threads { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    /// <summary>Threads of the other pages; 0: as many as alone.</summary>
    public int ThreadsTogether { get; set; }
    public int ThreadsValidator { get; set; }
    public int ThreadsPool { get; set; }
    /// <summary>Started from the validator page: alone, with the threads chosen there.</summary>
    public bool ForValidator { get; set; }
    public bool PauseOnBattery { get; set; } = true;
    /// <summary>Mines with 256 MB of memory instead of 2.3 GB, several times slower: for a server with other work.</summary>
    public bool Light { get; set; }
    /// <summary>How much of its time each thread works, in percent; with <see cref="CpuRandom"/> it wanders between the two others.</summary>
    public int CpuLimit { get; set; } = 100;
    public bool CpuRandom { get; set; }
    public int CpuFrom { get; set; } = 40;
    public int CpuTo { get; set; } = 90;
    /// <summary>Rests for RestFor minutes after every RestAfter minutes of mining.</summary>
    public bool Rests { get; set; }
    public int RestAfter { get; set; } = 50;
    public int RestFor { get; set; } = 10;
    /// <summary>Mining in the open pool, instead of alone.</summary>
    public bool Together { get; set; }
    /// <summary>Mining in the pool of a validator, <see cref="Pool"/>.</summary>
    public bool ForPool { get; set; }
    /// <summary>The pool of a validator that was joined, as it was then; null: none yet.</summary>
    public PoolOffer? Pool { get; set; }
    public string PoolName { get; set; } = "";
    /// <summary>Everybody may join the pool of the validator on this computer, for this fee in percent.</summary>
    public bool PoolPublic { get; set; }
    public int PoolFee { get; set; } = 1;
    /// <summary>Other members to connect to, as host:port.</summary>
    public List<string> PoolPeers { get; set; } = [];
    /// <summary>Connect through Tor: the node and the other members. Not set: as in Bitgem Wallet.</summary>
    public bool? Tor { get; set; }
    /// <summary>The two-letter code of the only country to leave the Tor network from, or null: any, which Tor chooses.</summary>
    public string? TorCountry { get; set; }
    /// <summary>Minutes after which the connections to other members leave Tor from a new exit; 0: only when Tor itself changes it.</summary>
    public int TorNewExitMinutes { get; set; }
    public List<MinedBlock> Blocks { get; set; } = [];
    /// <summary>It was mining, and does so again after the computer was off.</summary>
    public bool GoOn { get; set; }
}

public enum MiningState { Off, Preparing, Mining, Battery, Waiting, Resting }

/// <summary>One line of the mining log. Good: a block was found or taken.</summary>
public sealed record LogLine(DateTime At, string Text, bool Good);

/// <summary>Mines with a node on this computer, which can be the one of Bitgem Wallet.</summary>
public sealed partial class MiningService : IDisposable
{
    /// <summary>Average number of hashes for a practice block. There, the network itself asks for almost none, and would be flooded with blocks.</summary>
    public const int PracticeWork = 300_000;

    private readonly Node _node;
    private readonly Network _net;
    private readonly string _engineProgram, _file;
    private readonly Func<bool> _tor, _onBattery;
    private readonly BigInteger _easiest;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, BlockDraft> _drafts = [];
    /// <summary>Work that a phone has. The block itself is made again when the phone finds a share: in a large pool it is long, and there are many phones.</summary>
    private sealed record LightDraft(PoolService.LightMember For, double At, JsonElement Template, BlockRest Rest, ShareNode? Parent, ShareInfo Info, uint Time, byte[] Random)
    {
        public BlockDraft Make(PoolService pool) { var d = BlockDraft.From(Template, r => pool.Again(Parent, Info, r), Time, Rest, Random); d.Info = Info; return d; }
    }
    private readonly ConcurrentDictionary<string, LightDraft> _lightDrafts = [];
    private readonly ConcurrentQueue<PoolService.LightMember> _lightNew = new();
    private Task _lightWork = Task.CompletedTask;
    private (string Share, string Block, double At) _lightFor;
    private long _lightJob;
    private readonly ConcurrentQueue<(PoolService.LightMember For, string Job, uint Nonce, byte[] RandomX)> _lightFound = new();
    private readonly Queue<(double At, long Hashes)> _rates = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew(), _mined = new();
    private readonly Lock _lock = new();
    private MiningEngine? _engine;
    private bool _light;
    private Task _loop = Task.CompletedTask;
    private BlockDraft? _draft;
    private double _draftAt, _checkedAt = double.MinValue, _freeSince = -1;
    private int _job, _threads, _loggedHeight, _fileLines;
    private volatile bool _wanted;
    private bool _preparing, _onBatteryLogged, _wasConnected;
    private double _speedLoggedAt;
    private string? _lastWait;
    private readonly Stopwatch _prepareClock = new();
    private readonly List<LogLine> _log = [];
    private readonly string _logFile;
    /// <summary>Lines kept in the window and in miner.log.</summary>
    public const int LogSize = 500;

    public MinerData Data { get; private set; }
    public MiningState State { get; private set; }
    /// <summary>Hashes per second, 0 while that is not known.</summary>
    public double Speed { get; private set; }
    public int Percent => Remote ? _seen.Percent : _engine?.Percent ?? 0;
    public TimeSpan Elapsed => Remote ? TimeSpan.FromSeconds(_seen.Elapsed) : _mined.Elapsed;
    public bool Connected { get; private set; }
    public int Height { get; private set; }
    /// <summary>Hashes that a block needs on average, 0 while that is not known.</summary>
    public double Work { get; private set; }
    public long Reward { get; private set; }
    /// <summary>Hashes per second of everybody. On the practice network that is only this computer.</summary>
    public double NetworkSpeed { get; private set; }
    /// <summary>Why it waits or stopped, or null.</summary>
    public string? Problem { get; private set; }
    public bool Wanted => _wanted;
    public PoolService? Pool => _pool;
    private PoolService? _pool;
    private readonly ConcurrentQueue<(Share Share, long Mine, MineMode For)> _poolBlocks = new();
    // Only for tests: other rules, a slow engine of 256 MB, and where the pool listens.
    public PoolRules PoolRules { get; init; } = new();
    public bool LightEngine { get; init; }
    /// <summary>Where the pool listens. The practice network only has members on this computer, so there it is only this computer.</summary>
    public System.Net.IPAddress? PoolBind { get; init; }
    public int? PoolPort { get; init; }

    public MiningService(Node node, Network net, string engineProgram, string dataFile, Func<bool> tor, Func<bool> onBattery, int practiceWork = PracticeWork)
    {
        (_node, _net, _engineProgram, _file, _tor, _onBattery) = (node, net, engineProgram, dataFile, tor, onBattery);
        _logFile = Path.Combine(Path.GetDirectoryName(dataFile)!, "miner.log");
        _easiest = net.Practice ? BigInteger.Pow(2, 256) / practiceWork - 1 : BigInteger.Pow(2, 256) - 1;
        try { Data = JsonSerializer.Deserialize<MinerData>(File.ReadAllText(dataFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Data = new(); }
        Data.Threads = Math.Clamp(Data.Threads, 1, Environment.ProcessorCount);
        Data.ThreadsPool = Math.Clamp(Data.ThreadsPool > 0 ? Data.ThreadsPool : Data.Threads, 1, Environment.ProcessorCount);
        Data.ThreadsTogether = Math.Clamp(Data.ThreadsTogether > 0 ? Data.ThreadsTogether : Data.Threads, 1, Environment.ProcessorCount);
        Data.ThreadsValidator = Math.Clamp(Data.ThreadsValidator > 0 ? Data.ThreadsValidator : Data.Threads, 1, Environment.ProcessorCount);
        Data.PoolFee = Math.Clamp(Data.PoolFee, 0, PoolOffer.MaxFee);
        (Data.CpuLimit, Data.CpuFrom, Data.CpuTo) = (Math.Clamp(Data.CpuLimit, 1, 100), Math.Clamp(Data.CpuFrom, 1, 100), Math.Clamp(Data.CpuTo, 1, 100));
        (Data.RestAfter, Data.RestFor) = (Math.Clamp(Data.RestAfter, 1, MostRest), Math.Clamp(Data.RestFor, 1, MostRest));
        // The file may have been changed by hand, or come from another network.
        if (Data.Pool is { } pool) try { if (!Bech32m.IsVault(pool.PayTo, net)) Bech32m.Decode(pool.PayTo, net); if (pool.Fee is < 0 or > PoolOffer.MaxFee || pool.Validator.Length != 64) Data.Pool = null; } catch (WalletException) { Data.Pool = null; }
        Board = new(net, NameAsync);
        if (Data.Address.Length > 0) try { Bech32m.Decode(Data.Address, net); } catch (WalletException) { Data.Address = ""; }
    }

    public void Begin() { _loop = Task.Run(LoopAsync); _boardLoop = Task.Run(BoardAsync); }

    // ---- Pools of validators ----

    /// <summary>The pools that are open now.</summary>
    public PoolBoard Board { get; }
    private Task _boardLoop = Task.CompletedTask;
    /// <summary>The key of the validator on this computer, once its GEM are locked.</summary>
    public Func<PoolKey?> OwnPool { get; set; } = () => null;
    /// <summary>The name of a validator on the chain, or null when it is none. The tests have validators without a chain.</summary>
    public Func<string, Task<string?>>? Names { get; set; }
    /// <summary>Somebody looks at the list of pools.</summary>
    public bool Browsing { get => _browsing; set { if (_browsing == value) return; _browsing = value; if (Tell("browsing", value)) return; if (value) _askNow = true; } }
    private volatile bool _browsing, _askNow;
    /// <summary>How many times it still says that the pool is closed.</summary>
    private volatile int _farewell;
    private long _offerTime;
    public int PoolPortNow => Remote ? _seen.PoolPort : PoolPort ?? PoolRules.PortOf(_net);

    private PoolRules OwnRules(PoolKey k) => PoolRules with { Tag = PoolOffer.TagOf(k.Id, Data.PoolFee, k.PayTo), Fee = Data.PoolFee, FeeTo = k.PayTo };
    /// <summary>The pool to mine in now, or null for mining alone.</summary>
    private PoolRules? WantedPool => Mode switch
    {
        MineMode.Together => PoolRules,
        MineMode.Pool when Data.Pool is { } p => PoolRules with { Tag = p.Tag, Fee = p.Fee, FeeTo = p.PayTo },
        MineMode.Validator when Data.PoolPublic && OwnPool() is { } k => OwnRules(k),
        _ => null,
    };
    /// <summary>Mining with others: in the pool that was joined, or in the open pool of the validator here.</summary>
    public bool InPool => WantedPool is not null;
    /// <summary>The pool of the validator on this computer runs here.</summary>
    public bool OwnRuns => Remote ? _seen.OwnRuns : Data.PoolPublic && _pool is { } p && OwnPool() is { } k && p.Rules.Tag == OwnRules(k).Tag;

    public void SetPublic(bool on)
    {
        if (Data.PoolPublic == on) return;
        Data.PoolPublic = on;
        if (Tell("public", on)) return;
        Save();
        Board.ForgetReach();
        _askNow = true;
        Wake();
    }

    /// <summary>Another fee is another pool: members see it in the list and join again if they want.</summary>
    public void SetPoolFee(int percent) { if (Data.PoolFee == percent) return; Data.PoolFee = Math.Clamp(percent, 0, PoolOffer.MaxFee); if (Tell("fee", Data.PoolFee)) return; Save(); _askNow = true; Wake(); }

    /// <summary>Joins the pool of a validator. When this computer mines, it goes on there at once.</summary>
    public void Join(PoolOffer offer, string name)
    {
        (Data.Pool, Data.PoolName) = (offer, name);
        if (Remote) (Data.Together, Data.ForValidator, Data.ForPool) = (false, false, true);
        if (Tell("join", offer, name)) return;
        Save();
        SetMode(MineMode.Pool);
        Wake();
    }
    /// <summary>Members of the pool that runs here, with this computer.</summary>
    public int MembersNow => Remote ? _seen.Members : _pool is { } p ? p.OthersPaid(Data.Address, ProofAddress()) + 1 : 0;
    /// <summary>The blocks that a page shows.</summary>
    public List<MinedBlock> BlocksOf(MineMode page) => [.. Blocks.Where(b => page switch
    {
        MineMode.Together => b.Pool && b.For is null or MineMode.Together,
        MineMode.Pool => b.For == MineMode.Pool && b.Pool,
        MineMode.Validator => !b.Pool || b.For == MineMode.Validator,
        _ => !b.Pool,
    })];

    private async Task<string?> NameAsync(string validator)
    {
        if (Names is { } n) return await n(validator);
        var v = await _node.CallAsync("getvalidator", validator);
        if (!v.TryGetProperty("end", out _) || v.GetProperty("removed").GetBoolean() || v.TryGetProperty("exit", out var exit) && exit.GetInt32() > 0) return null;
        return PoolLook.NameOr(v.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "", validator);
    }

    private async Task BoardAsync()
    {
        double last = double.MinValue;
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(500, _stop.Token); } catch (OperationCanceledException) { return; }
            var now = _clock.Elapsed.TotalSeconds;
            bool own = OwnRuns;
            if (Remote) continue;
            if (!Connected && !Browsing && !own || !(Browsing || own || _farewell > 0 || _pool is not null)) continue;
            if (!_askNow && now - last < (_net.Practice ? 3 : Browsing || own ? 30 : 60)) continue;
            (_askNow, last) = (false, now);
            try { await AskBoardAsync(own); }
            catch (Exception e) when (e is HttpRequestException or IOException or RpcException or UnauthorizedAccessException or WalletException or OperationCanceledException or DllNotFoundException) { }
        }
    }

    private async Task AskBoardAsync(bool own)
    {
        PoolOffer? offer = null;
        // That the pool is closed is said a few times, so that it gets around.
        if ((own || _farewell > 0) && OwnPool() is { } key)
        {
            var pool = own ? _pool : null;
            offer = PoolOffer.Make(_net, key, Data.PoolFee, own, own ? MembersNow : 0, (long)(pool?.Speed ?? 0), _offerTime);
            _offerTime = offer.Time;
            await Board.TakeAsync(offer);
        }
        List<string> fixedOnes = [.. Data.PoolPeers], others = [.. _pool?.KnownHosts ?? [], .. Board.Open.SelectMany(o => Board.HostsOf(o.Offer.Tag))];
        if (!_net.Practice)
            foreach (var n in (await _node.CallAsync("getpeerinfo")).EnumerateArray())
            {
                var addr = n.GetProperty("addr").GetString() ?? "";
                if (System.Net.IPEndPoint.TryParse(addr, out var ep)) others.Add(PoolService.Key(ep.Address, PoolRules.PortOf(_net)));
                // The node names the meeting point by its name, not by its address.
                else if (_net.MeetingPoint is { } first && addr.Split(':')[0].Equals(first, StringComparison.OrdinalIgnoreCase)) fixedOnes.Add($"{first}:{PoolRules.PortOf(_net)}");
            }
        var ask = fixedOnes.Concat(others.Distinct().Where(a => PoolService.Acceptable(a, _net)).OrderBy(_ => Random.Shared.Next())).Distinct().Take(8).ToList();
        var (serves, port, tor) = (_pool?.Rules.Tag ?? "", _pool?.Port ?? 0, !_net.Practice && _tor());
        Board.Serving = serves;
        var answers = await Task.WhenAll(ask.Select(a => Board.AskAsync(a, stop => PoolService.DialAsync(a, tor ? "127.0.0.1:9050" : null, stop), offer, serves, port, _stop.Token)));
        if (own) _farewell = 3; else if (offer is not null && answers.Any(a => a)) _farewell--;
    }
    public void Save()
    {
        if (Remote) return; // these are the choices of the other computer, which keeps them
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".new", JsonSerializer.Serialize(Data));
            File.Move(_file + ".new", _file, true);
        }
    }

    /// <summary>Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public void SetAddress(string address)
    {
        if (address.Length > 0) Bech32m.Decode(address, _net);
        Data.Address = address.Trim().ToLowerInvariant();
        if (Tell("address", Data.Address)) return;
        Save();
        if (address.Length == 0) Stop();
        _draftAt = double.MinValue; // the next block must not pay the old one
        Wake();
    }

    /// <summary>Keeps the validator address of a new validator, or frees it again when empty. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public void SetRedeem(string address, bool phone = false)
    {
        address = address.Trim().ToLowerInvariant();
        if (address.Length > 0) Bech32m.Read(address, _net);
        // Another wallet does not take over the reward address of the last one.
        if (address != Data.Redeem) Data.Reward = "";
        (Data.Redeem, Data.Phone) = (address, phone);
        if (Tell("redeem", address, phone)) return;
        Save();
    }

    /// <summary>Throws <see cref="WalletException"/> for a name that a validator cannot have.</summary>
    public void SetName(string name)
    {
        name = name.Trim();
        if (ValidatorService.NameProblem(name) is { } wrong) throw new WalletException(wrong);
        Data.Name = name;
        if (Tell("name", name)) return;
        Save();
    }

    /// <summary>Keeps the reward address of a new validator, or frees it again when empty. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public void SetReward(string address)
    {
        address = address.Trim().ToLowerInvariant();
        if (address.Length > 0) Bech32m.Read(address, _net);
        Data.Reward = address;
        if (Tell("reward", address)) return;
        Save();
    }

    /// <summary>Back to the first start: no addresses, no blocks, no log, and the settings of a new app. Only Tor stays as it
    /// was chosen, so that nothing connects without it unexpectedly.</summary>
    public void Reset()
    {
        Stop();
        var fresh = new MinerData();
        lock (_lock)
        {
            (Data.Address, Data.Redeem, Data.Reward, Data.Phone, Data.Threads, Data.PauseOnBattery, Data.Together) = ("", "", "", false, fresh.Threads, fresh.PauseOnBattery, false);
            (Data.ThreadsTogether, Data.ThreadsValidator, Data.ForValidator) = (fresh.Threads, fresh.Threads, false);
            (Data.ThreadsPool, Data.ForPool, Data.Name) = (fresh.Threads, false, "");
            (Data.Pool, Data.PoolName, Data.PoolPublic, Data.PoolFee) = (null, "", false, fresh.PoolFee);
            Data.Blocks.Clear();
            Data.PoolPeers.Clear();
        }
        Save();
        lock (_log)
        {
            _log.Clear();
            _logEpoch++;
            _fileLines = 0;
            // Another program may hold the file; that must not keep the person out of the app.
            try { File.Delete(_logFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        _draftAt = double.MinValue;
        Wake();
    }

    public MineMode Mode => Data.Together ? MineMode.Together : Data.ForPool && Data.Pool is not null ? MineMode.Pool : Data.ForValidator ? MineMode.Validator : MineMode.Alone;
    /// <summary>The threads it mines with, those of its mode.</summary>
    public int Threads => ThreadsOf(Mode);
    public int ThreadsOf(MineMode mode) => mode switch { MineMode.Together => Data.ThreadsTogether, MineMode.Pool => Data.ThreadsPool, MineMode.Validator => Data.ThreadsValidator, _ => Data.Threads };

    public void SetMode(MineMode mode)
    {
        // Without a pool there is nothing to change to.
        if (Mode == mode || mode == MineMode.Pool && Data.Pool is null) return;
        var (before, threads) = (InPool, Threads);
        (Data.Together, Data.ForValidator, Data.ForPool) = (mode == MineMode.Together, mode == MineMode.Validator, mode == MineMode.Pool);
        if (Tell("mode", (int)mode)) return;
        Save();
        if (InPool || before)
        {
            _draftAt = double.MinValue;
            if (_wanted) Write(mode == MineMode.Pool ? $"Mining in the pool of {PoolLook.NameOr(Data.PoolName, Data.Pool!.Validator)} from now on" : InPool ? "Mining together from now on" : "Mining alone from now on");
        }
        if (_wanted && Threads != threads) Write($"Threads set to {Threads}");
        Wake();
    }

    /// <summary>Light mode on or off, see <see cref="MinerData.Light"/>.</summary>
    public void SetLight(bool on)
    {
        if (Data.Light == on) return;
        Data.Light = on;
        if (Tell("light", on)) return;
        Save();
        if (_wanted) Write(on ? "Changing to light mode" : "Changing to fast mode");
        Wake();
    }

    public void SetThreads(MineMode mode, int n)
    {
        if (ThreadsOf(mode) == n) return;
        if (mode == MineMode.Together) Data.ThreadsTogether = n; else if (mode == MineMode.Pool) Data.ThreadsPool = n; else if (mode == MineMode.Validator) Data.ThreadsValidator = n; else Data.Threads = n;
        if (Tell("threads", (int)mode, n)) return;
        Save();
        if (_wanted && mode == Mode) Write($"Threads set to {n}");
        Wake();
    }

    // ---- How hard it works ----

    /// <summary>Minutes: the longest time between rests, and the longest rest.</summary>
    public const int MostRest = 600;
    private readonly Stopwatch _sinceRest = new(), _rest = new();
    private int _limit = 100, _goal;
    private double _limitAt, _holdUntil;
    /// <summary>For tests: how long a minute of the rests is, in seconds.</summary>
    public double RestMinute { get; init; } = 60;
    /// <summary>How much of its time each thread works at this moment, in percent.</summary>
    public int LimitNow => Remote ? _seen.LimitNow : _limit;
    /// <summary>Seconds until it goes on after a rest.</summary>
    public double RestLeft => Remote ? _seen.RestLeft : _rest.IsRunning ? Math.Max(0, Data.RestFor * RestMinute - _rest.Elapsed.TotalSeconds) : 0;

    /// <summary>The same percentage all the time.</summary>
    public void SetCpu(int percent)
    {
        (Data.CpuRandom, Data.CpuLimit) = (false, Math.Clamp(percent, 1, 100));
        if (Tell("cpu", Data.CpuLimit)) return;
        Save();
        Wake();
    }

    /// <summary>A percentage that wanders slowly between two others. Only on the computer of the person, not on a rented server.</summary>
    public void SetCpuRandom(int from, int to)
    {
        if (Remote) return;
        (from, to) = (Math.Clamp(from, 1, 100), Math.Clamp(to, 1, 100));
        (Data.CpuRandom, Data.CpuFrom, Data.CpuTo) = (true, Math.Min(from, to), Math.Max(from, to));
        _goal = 0;
        Save();
        Wake();
    }

    public void SetRests(bool on, int after, int rest)
    {
        (Data.Rests, Data.RestAfter, Data.RestFor) = (on, Math.Clamp(after, 1, MostRest), Math.Clamp(rest, 1, MostRest));
        if (Tell("rests", on, Data.RestAfter, Data.RestFor)) return;
        Save();
        Wake();
    }

    /// <summary>The percentage for this moment. A random one moves at most 2 a second, so that the temperature does not jump.</summary>
    private int NextLimit(double now)
    {
        if (!Data.CpuRandom) return Data.CpuLimit;
        if (now - _limitAt < 0.9) return _limit;
        _limitAt = now;
        if (_goal < Data.CpuFrom || _goal > Data.CpuTo) (_goal, _holdUntil) = (Random.Shared.Next(Data.CpuFrom, Data.CpuTo + 1), 0);
        if (_limit != _goal) { _holdUntil = 0; return _limit + Math.Clamp(_goal - _limit, -2, 2); }
        if (_holdUntil == 0) _holdUntil = now + Random.Shared.Next(20, 91);
        else if (now >= _holdUntil) (_goal, _holdUntil) = (Random.Shared.Next(Data.CpuFrom, Data.CpuTo + 1), 0);
        return _limit;
    }

    /// <summary>Whether it rests now.</summary>
    private bool Resting()
    {
        if (_rest.IsRunning && (!Data.Rests || RestLeft <= 0))
        {
            _rest.Reset();
            _sinceRest.Reset();
            Write("The rest is over, mining goes on");
        }
        if (Data.Rests && !_rest.IsRunning && _sinceRest.Elapsed.TotalSeconds >= Data.RestAfter * RestMinute)
        {
            _rest.Restart();
            Write($"Resting for {Data.RestFor} minute{(Data.RestFor == 1 ? "" : "s")}");
        }
        return _rest.IsRunning;
    }

    /// <summary>In an app with a window: Start and Stop are remembered for <see cref="Opened"/>.</summary>
    private bool _remembers;

    /// <summary>Call once after <see cref="Begin"/>. When the computer opened the app by itself, it goes on mining if it was mining when the computer went off.</summary>
    public void Opened(bool byComputer)
    {
        _remembers = true;
        if (byComputer && Data.GoOn) Start(); else GoOn(false);
    }

    public void Start()
    {
        if (Data.Address.Length == 0) return;
        if (Remote) { (_wanted, State, Problem) = (true, MiningState.Preparing, null); Tell("start"); return; }
        Problem = null; _mined.Reset(); _sinceRest.Reset(); _rest.Reset(); _wanted = true; State = MiningState.Preparing;
        (_lastWait, _loggedHeight, _onBatteryLogged, _speedLoggedAt) = (null, 0, false, _clock.Elapsed.TotalSeconds);
        if (_remembers) GoOn(true);
        Write($"Started · {Threads} thread{(Threads == 1 ? "" : "s")} · pays to {Data.Address[..Math.Min(12, Data.Address.Length)]}…{Data.Address[^6..]}");
        Wake();
    }
    public void Stop() { if (Remote) { (_wanted, State, Problem) = (false, MiningState.Off, null); Tell("stop"); return; } if (_remembers) GoOn(false); if (_wanted) Write("Stopped"); _wanted = false; State = MiningState.Off; Wake(); }

    /// <summary>Address of the validator of this computer while the network still has to see that it mines: a coinbase must pay
    /// it now and then (docs/FINALITY.md 12). Alone, 1% of the block goes there; together, one share.</summary>
    public Func<string?> ProofAddress { get; set; } = () => null;
    /// <summary>It mines, or will in a moment.</summary>
    public bool Works => _wanted && State is MiningState.Mining or MiningState.Preparing or MiningState.Waiting or MiningState.Resting;

    /// <summary>The node that this service keeps running, for the validator next to it.</summary>
    public Task<JsonElement> NodeAsync(string method, params object?[] args) => _node.CallAsync(method, null, _stop.Token, args);
    /// <summary>A line of the validator in the same log.</summary>
    public void Note(string text, bool good) => Write(text, good);

    /// <summary>The log, the newest line first.</summary>
    public List<LogLine> Log { get { lock (_log) return [.. _log.AsEnumerable().Reverse()]; } }
    /// <summary>Each new line of the log, as it is written.</summary>
    public event Action<LogLine>? Logged;
    public string LogFile => _logFile;
    /// <summary>A nonce that was just tried and the top of its result, while mining.</summary>
    public (uint Nonce, string Result)? Sample => Remote ? _seen is { Nonce: { } n, Result: { } r } ? (n, r) : null : State == MiningState.Mining ? _engine?.Sample : null;

    private void Write(string text, bool good = false)
    {
        var line = new LogLine(DateTime.Now, text, good);
        lock (_log)
        {
            _log.Add(line);
            _logTotal++;
            if (_log.Count > LogSize) _log.RemoveRange(0, _log.Count - LogSize);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logFile)!);
                // The file may grow to twice the size, then it is cut back.
                if (_fileLines == 0 && File.Exists(_logFile)) _fileLines = File.ReadLines(_logFile).Count();
                if (++_fileLines > 2 * LogSize)
                {
                    var keep = File.ReadLines(_logFile).TakeLast(LogSize - 1).Append(Format(line)).ToList();
                    File.WriteAllLines(_logFile, keep);
                    _fileLines = keep.Count;
                }
                else File.AppendAllLines(_logFile, [Format(line)]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Logged?.Invoke(line);
    }
    public static string Format(LogLine l) => $"{l.At:yyyy-MM-dd HH:mm:ss}  {l.Text}";
    private void Wake() { try { _signal.Release(); } catch (SemaphoreFullException) { } }

    /// <summary>Blocks that were found on this network, the newest first. An old entry without a network that the node does not know is of another one.</summary>
    public List<MinedBlock> Blocks { get { lock (_lock) return [.. Data.Blocks.Where(b => b.Net == _net.Chain || b.Net is null && b.Confirmations != 0).Reverse()]; } }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { if (!Remote) await RoundAsync(); }
            catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException) { Connected = false; Lost(); }
            catch (RpcException e) { Wait(e.Code == -10 ? "The Bitgem node is still reading the newest blocks" : e.Code == -9 ? "Looking for other computers on the network" : e.Message); }
            catch (Exception e) when (e is WalletException or System.ComponentModel.Win32Exception) { Fail(e.Message); }
            catch (OperationCanceledException) { }
            try { await _signal.WaitAsync(1000, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    private void Lost() { if (_wasConnected) Write("Lost the Bitgem node"); _wasConnected = false; }

    private void Wait(string why)
    {
        if (_wanted && why != _lastWait) Write(why);
        _lastWait = why;
        _engine?.Pause();
        _draft = null;
        _mined.Stop();
        _sinceRest.Stop();
        if (_wanted) (State, Problem) = (MiningState.Waiting, why);
    }

    private void Fail(string why)
    {
        Write($"Stopped: {why}");
        _wanted = false;
        CloseEngine();
        (State, Problem) = (MiningState.Off, why);
    }

    private void ClosePool() { _pool?.Dispose(); _pool = null; _lightDrafts.Clear(); _lightNew.Clear(); (_lightTemplate, _lightFor) = (null, default); }
    private volatile bool _torChanged;

    /// <summary>Turns Tor on or off; the node of this app and the pool then connect again the new way.</summary>
    public void SetTor(bool on) { Data.Tor = on; Save(); _torChanged = true; Wake(); }
    public bool Tor => !Remote && _tor();
    private void CloseEngine() { ClosePool(); _engine?.Dispose(); _engine = null; _draft = null; _drafts.Clear(); _rates.Clear(); Speed = 0; _mined.Stop(); _preparing = false; }

    private async Task RoundAsync()
    {
        if (!_wanted && _engine is not null) CloseEngine();
        var want = _wanted ? WantedPool : null;
        if (_pool is { } old && old.Rules.Tag != want?.Tag) { ClosePool(); _drafts.Clear(); (_draft, _draftAt) = (null, double.MinValue); Board.Serving = ""; }
        if (_torChanged)
        {
            _torChanged = false;
            ClosePool();
            // A node of Bitgem Wallet keeps the setting of the wallet.
            if (_node.Own && _node.Tor != _tor()) { Write(_tor() ? "Connecting through Tor" : "Connecting without Tor"); await _node.StopAsync(); }
        }
        Connected = await _node.JoinAsync(_stop.Token);
        if (!Connected)
        {
            Lost();
            Wait("Waiting for the Bitgem node");
            // Bitgem Wallet may be about to start or stop one, so only step in when nobody has the files for a moment.
            if (_node.InUse) { _freeSince = -1; return; }
            if (_freeSince < 0) _freeSince = _clock.Elapsed.TotalSeconds;
            if (_clock.Elapsed.TotalSeconds - _freeSince < 1.5) return;
            _freeSince = -1;
            Write("Starting the Bitgem node");
            await _node.StartAsync(_tor(), _stop.Token);
            Connected = true;
        }
        if (_engine is { } running) while (running.Found.TryDequeue(out var f)) await SubmitAsync(f.Job, f.Nonce, f.RandomX, f.Commitment);
        while (_lightFound.TryDequeue(out var lf)) await LightSubmitAsync(lf.For, lf.Job, lf.Nonce, lf.RandomX);
        await PoolBlocksAsync();
        var tip = (await _node.CallAsync("getbestblockhash")).GetString()!;
        var now = _clock.Elapsed.TotalSeconds;
        if (now - _checkedAt > 5 || _draft is { } d && d.Previous != tip || !_wasConnected) { _checkedAt = now; await CheckBlocksAsync(); }
        if (!_wasConnected) { _wasConnected = true; _lastWait = null; Write($"Connected to the node{(_node.Own ? "" : " of Bitgem Wallet")} · block {Height:N0}"); }

        if (!_wanted) return;
        if (_onBattery() && Data.PauseOnBattery)
        {
            _engine?.Pause();
            _draft = null;
            _mined.Stop();
            _rates.Clear();
            (State, Speed, Problem) = (MiningState.Battery, 0, null);
            if (!_onBatteryLogged) Write("Paused, the computer runs on battery");
            _onBatteryLogged = true;
            return;
        }
        if (_onBatteryLogged) { _onBatteryLogged = false; Write("Plugged in, mining goes on"); }
        if (Resting())
        {
            _engine?.Pause();
            _draft = null;
            _mined.Stop();
            _sinceRest.Stop();
            _rates.Clear();
            (State, Speed, Problem) = (MiningState.Resting, 0, null);
            return;
        }
        if (_engine is not null && _light != (LightEngine || Data.Light))
        {
            // Only the calculating starts again: the pool, its members and the validator go on.
            _engine.Dispose();
            (_engine, _draft, _preparing, Speed) = (null, null, false, 0);
            _drafts.Clear();
            _rates.Clear();
        }
        if (_engine is null)
        {
            _threads = Threads;
            _light = LightEngine || Data.Light;
            _engine = new MiningEngine(_engineProgram, _threads, _light);
            _limit = 100;
            // A random one begins at the lower end and climbs.
            if (Data.CpuRandom) _engine.Limit(_limit = Data.CpuFrom);
            _engine.Told += Wake;
        }
        if (want is not null && _pool is null)
        {
            bool open = want.Tag.Length == 0;
            _pool = new PoolService(_net, want, _node, _engineProgram, Path.GetDirectoryName(_file)!, _easiest, Write, PoolBind ?? (_net.Practice ? System.Net.IPAddress.Loopback : System.Net.IPAddress.Any), PoolPort ?? PoolRules.PortOf(_net), open ? Data.PoolPeers : [], !_net.Practice && _tor() ? "127.0.0.1:9050" : null, Board) { MyAddress = Data.Address, MyFee = want.Fee > 0 && OwnPool()?.PayTo == want.FeeTo };
            _pool.TipChanged += Wake;
            _pool.LightJoined += l => { _lightNew.Enqueue(l); Wake(); };
            _pool.LightFound += (l, job, nonce, rx) => { _lightFound.Enqueue((l, job, nonce, rx)); Wake(); };
            var page = Mode; // a block counts for the page of its pool, also when another one is open by now
            _pool.PoolBlock += (s, mine) => { _poolBlocks.Enqueue((s, mine, page)); Wake(); };
            _pool.Begin();
            if (!open) Write(Mode == MineMode.Pool ? $"Joined the pool of {PoolLook.NameOr(Data.PoolName, Data.Pool!.Validator)} · fee {want.Fee}%" : $"Your pool is open to everybody · fee {want.Fee}%");
            Board.Serving = want.Tag;
            _askNow = true;
            Write($"Mining together · share chain at {_pool.Height + 1:N0} shares{(_pool.Port > 0 ? $" · listening on port {_pool.Port}" : "")}");
            if (_net.Practice) Write("Practice network: only members on this computer can join");
        }
        if (_pool is { } pool) pool.MyAddress = Data.Address;
        if (_engine.Problem is { } p) { Fail(p); return; }
        if (_threads != Threads) { _engine.Threads(_threads = Threads); _rates.Clear(); }
        if (NextLimit(now) is var limit && limit != _limit) _engine.Limit(_limit = limit);
        if (_draft is null || _draft.Previous != tip || now - _draftAt > (_pool is null ? 30 : 5) || _pool is not null && _draft.Info?.Previous != _pool.TipId || _pool is null && _draft.Info is not null)
        {
            var address = Data.Address;
            if (address.Length == 0) return;
            var proof = ProofAddress();
            if (proof == address) proof = null; // mining pays the validator's owner anyway
            var t = await _node.CallAsync("getblocktemplate", null, _stop.Token, new { rules = new[] { "segwit" } });
            _net.Reached(t.GetProperty("height").GetInt32() - 1);
            if (_pool is { } together)
            {
                if (proof is not null && together.SharesOf(proof).Count == 0) address = proof;
                if (together.Plan(address, t.GetProperty("coinbasevalue").GetInt64()) is not { } plan) { Wait("Getting the share chain from the other members"); return; }
                _draft = BlockDraft.From(t, _ => plan.Outputs, plan.Time);
                _draft.Info = plan.Info;
                _lightTemplate = t;
            }
            else if (proof is not null)
            {
                _draft = BlockDraft.From(t, r => [(r - r / 100, BlockDraft.PayTo(Bech32m.Decode(address, _net))), (r / 100, BlockDraft.PayTo(proof, _net))]);
                _draft.Proof = _draft.Reward / 100;
            }
            else _draft = BlockDraft.From(t, Bech32m.Decode(address, _net));
            _draftAt = now;
            if (_drafts.Count > 8) _drafts.Clear();
            var id = (++_job).ToString();
            _drafts[id] = _draft;
            var target = BigInteger.Min(_draft.Target, _easiest);
            // Together: the engine looks for shares, and some of them are blocks too.
            var job = _draft.Info is { } info ? BigInteger.Max(info.Target, target) : target;
            _engine.Job(id, _draft.Header, job);
            Work = Math.Pow(2, 256) / ((double)job + 1);
            Reward = _draft.Reward;
            if (_draft.Height != _loggedHeight) { _loggedHeight = _draft.Height; Write($"Working on block {_draft.Height:N0} · target {Top(target)}…" + (_draft.Info is { } i ? $" · share target {Top(i.Target)}…" : "")); }
            // In the first hours not from block 0, whose time says nothing about mining.
            if (!_net.Practice) NetworkSpeed = (await _node.CallAsync("getnetworkhashps", Math.Clamp(_draft.Height - 2, 1, 60))).GetDouble();
        }
        if (_pool is { } lit) LightWork(lit);
        if (!_wanted) return;
        Problem = null;
        _lastWait = null;
        if (!_engine.Ready)
        {
            if (!_preparing) { _preparing = true; _prepareClock.Restart(); Write(_light ? "Preparing light mode" : "Preparing the RandomX dataset, 2.3 GB of memory"); }
            State = MiningState.Preparing;
            return;
        }
        if (_preparing) { _preparing = false; Write(_light ? "Ready · light mode, less memory and slower" : $"Dataset ready in {_prepareClock.Elapsed.TotalSeconds:0.0} s" + (_engine.LargePages ? " · large pages, faster" : " · normal pages")); _speedLoggedAt = now; }
        State = MiningState.Mining;
        _mined.Start();
        _sinceRest.Start();
        _rates.Enqueue((now, _engine.Hashes));
        while (_rates.Count > 2 && now - _rates.Peek().At > 8) _rates.Dequeue();
        if (now - _rates.Peek().At > 1.5) Speed = Math.Max(0, (_engine.Hashes - _rates.Peek().Hashes) / (now - _rates.Peek().At));
        if (_net.Practice) NetworkSpeed = Speed;
        if (Speed > 0 && now - _speedLoggedAt >= 5) { _speedLoggedAt = now; Write($"Hashing · {Speed:N0} H/s · {_engine.Hashes / 1e6:0.00} M tried"); }
    }

    /// <summary>The first 16 hex digits of a 256-bit number.</summary>
    private static string Top(BigInteger n) => Convert.ToHexStringLower(n.ToByteArray(true, true)).PadLeft(64, '0')[..16];

    private async Task SubmitAsync(string job, uint nonce, byte[] randomX, BigInteger commitment)
    {
        if (!_drafts.TryGetValue(job, out var d)) return;
        _drafts.Remove(job);
        if (_draft == d) _draft = null; // go on with a new one
        var (hex, hash) = d.Finish(nonce, randomX);
        if (d.Info is { } info)
        {
            var share = new Share { Info = info, Header = d.HeaderWith(nonce, randomX), Coinbase = d.Coinbase, Branch = d.Branch };
            if (commitment <= info.Target && _pool is { } pool) { Write($"Share {info.Height:N0} found · nonce {nonce:N0} · counts for {Span(PoolRules.Window * PoolRules.ShareSeconds)}", true); pool.Found(share, commitment); }
            if (commitment > BigInteger.Min(d.Target, _easiest)) return;
            var said = await _node.CallAsync("submitblock", hex);
            if (said.ValueKind == JsonValueKind.String) { LastRefusal = said.GetString(); Write($"The node did not take block {d.Height:N0}: {LastRefusal}"); }
            else Write($"Your share is also block {d.Height:N0} · it pays every member", true);
            return;
        }
        Write($"Block {d.Height:N0} found · nonce {nonce:N0} · hash {hash[..8]}…{hash[^4..]}", true);
        var answer = await _node.CallAsync("submitblock", hex);
        // Anything but an empty answer: somebody else was faster, or the block is not valid.
        if (answer.ValueKind == JsonValueKind.String) { LastRefusal = answer.GetString(); Write($"The node did not take block {d.Height:N0}: {LastRefusal}"); return; }
        Write($"Node accepted block {d.Height:N0} · +{Amount.Short(d.Reward - d.Proof)} GEM", true);
        lock (_lock) Data.Blocks.Add(new() { Net = _net.Chain, Hash = hash, Height = d.Height, Reward = d.Reward - d.Proof, Confirmations = 1, For = Mode });
        Save();
    }
    private JsonElement? _lightTemplate;

    /// <summary>New work for the phones that mine through this member: the same block, with the share paying the phone. All get it for
    /// a new share or block and now and then for new payments; one that just joined gets it at once. Beside the mining loop, so that many phones do not hold it up.</summary>
    private void LightWork(PoolService pool)
    {
        if (_lightTemplate is not { } t || !_lightWork.IsCompleted) return;
        var now = _clock.Elapsed.TotalSeconds;
        var on = (pool.TipId, t.GetProperty("previousblockhash").GetString()!);
        bool all = (_lightFor.Share, _lightFor.Block) != on || now - _lightFor.At > 20;
        if (!all && _lightNew.IsEmpty) return;
        var joined = new List<PoolService.LightMember>();
        while (_lightNew.TryDequeue(out var l)) joined.Add(l);
        var lights = all ? pool.Lights : [.. joined];
        if (all) _lightFor = (on.TipId, on.Item2, now);
        if (lights.Length == 0) return;
        _lightWork = Task.Run(() =>
        {
            // What a phone finds for older work comes too late.
            foreach (var old in _lightDrafts.Where(d => now - d.Value.At > 90).ToList()) _lightDrafts.TryRemove(old.Key, out _);
            var rest = BlockRest.From(t);
            // Pool blocks a day: its part of the speed of the network, at 288 blocks a day (more on the test network).
            double day = NetworkSpeed > 0 ? Math.Min(1, pool.Speed / NetworkSpeed) * 288 : 0;
            var parts = pool.Parts();
            int peers = pool.Peers;
            foreach (var light in lights)
            {
                if (pool.PlanOn(light.Address, t.GetProperty("coinbasevalue").GetInt64()) is not { } plan) return;
                var random = RandomNumberGenerator.GetBytes(8);
                var d = BlockDraft.From(t, _ => plan.Outputs, plan.Time, rest, random);
                var id = "L" + Interlocked.Increment(ref _lightJob);
                _lightDrafts[id] = new(light, now, t, rest, plan.Parent, plan.Info, plan.Time, random);
                var job = BigInteger.Max(plan.Info.Target, BigInteger.Min(d.Target, _easiest));
                light.Send(new { t = "work", id, header = Convert.ToHexStringLower(d.Header), target = Convert.ToHexStringLower(job.ToByteArray(true, true)).PadLeft(64, '0'), height = d.Height, share = plan.Info.Height, reward = d.Reward, part = parts.GetValueOrDefault(light.Address), day, peers });
            }
        });
    }

    /// <summary>A share that a phone found: checked here with RandomX, then passed on like one of this computer, and sent to the node when it is also a block.</summary>
    private async Task LightSubmitAsync(PoolService.LightMember light, string job, uint nonce, byte[] randomX)
    {
        if (!_lightDrafts.TryGetValue(job, out var w) || w.For != light || _engine is not { Ready: true } engine || _pool is not { } pool) { light.Send(new { t = "took", id = job, share = false, block = false, why = "old work" }); return; }
        var d = w.Make(pool);
        var header = d.HeaderWith(nonce, randomX);
        var (right, commitment) = await engine.VerifyAsync(header, _stop.Token);
        if (!right || commitment > d.Info!.Target) { light.Send(new { t = "took", id = job, share = false, block = false, why = right ? "not enough work" : "wrong RandomX hash" }); light.Wrong(); return; }
        _lightDrafts.TryRemove(job, out _);
        Write($"A phone found share {d.Info.Height:N0} ({light.Name})", true);
        pool.Found(new Share { Info = d.Info, Header = header, Coinbase = d.Coinbase, Branch = d.Branch }, commitment);
        bool block = commitment <= BigInteger.Min(d.Target, _easiest);
        if (block)
        {
            var said = await _node.CallAsync("submitblock", d.Finish(nonce, randomX).Hex);
            if (said.ValueKind == JsonValueKind.String) { block = false; Write($"The node did not take block {d.Height:N0} of a phone: {said.GetString()}"); }
            else Write($"The phone's share is also block {d.Height:N0} · it pays every member", true);
        }
        light.Send(new { t = "took", id = job, share = true, block, height = d.Info.Height });
    }

    private static string Span(double s) => s < 5400 ? $"{s / 60:0} min" : $"{s / 3600:0.#} h";

    /// <summary>Blocks of the pool that pay this member, once the node knows them.</summary>
    private async Task PoolBlocksAsync()
    {
        for (int i = _poolBlocks.Count; i > 0 && _poolBlocks.TryDequeue(out var b); i--)
        {
            int height;
            try { height = (await _node.CallAsync("getblockheader", b.Share.Id)).GetProperty("height").GetInt32(); }
            catch (RpcException) { if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - b.Share.Time < 120) _poolBlocks.Enqueue(b); continue; }
            lock (_lock)
            {
                if (Data.Blocks.Any(x => x.Hash == b.Share.Id)) continue;
                if (b.Mine > 0) Data.Blocks.Add(new() { Net = _net.Chain, Hash = b.Share.Id, Height = height, Reward = b.Mine, Confirmations = 1, Pool = true, For = b.For });
            }
            Write(b.Mine > 0 ? $"Pool found block {height:N0} · you get {Amount.Short(b.Mine)} GEM" : $"Pool found block {height:N0}", b.Mine > 0);
            Save();
        }
    }

    /// <summary>What the node said when it did not take a block, for the tests.</summary>
    public string? LastRefusal { get; private set; }

    private async Task CheckBlocksAsync()
    {
        Height = (await _node.CallAsync("getblockcount")).GetInt32();
        _net.Reached(Height);
        List<MinedBlock> all;
        lock (_lock) all = [.. Data.Blocks.Where(b => b.Net is null || b.Net == _net.Chain)];
        // Deep blocks do not change any more.
        foreach (var b in all.Where(b => b.Confirmations <= 110))
            try
            {
                var before = b.Confirmations;
                b.Confirmations = (await _node.CallAsync("getblockheader", b.Hash)).GetProperty("confirmations").GetInt32();
                b.Net = _net.Chain; // the node knows it
                if (before > 0 && b.Confirmations < 0) Write($"Another block {b.Height:N0} won, this one does not count");
            }
            catch (RpcException e) when (e.Code == -5) { b.Confirmations = 0; }
    }

    /// <summary>Stops the node only when it is the one that this app started.</summary>
    public async Task CloseAsync()
    {
        _wanted = false;
        _stop.Cancel();
        await _loop;
        await _boardLoop;
        CloseEngine();
        if (_node.Own) await _node.StopAsync();
    }

    public void Dispose() { _engine?.Dispose(); _stop.Dispose(); _signal.Dispose(); }
}
