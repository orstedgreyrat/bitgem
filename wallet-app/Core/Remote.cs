// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bitgem.Wallet;

// Bitgem Miner as a remote control (docs/VPS.md). On the VPS runs bitgem-miner-cli --serve with the same MiningService and
// ValidatorService as in the app. It listens on a Unix socket that only its own user can open; the app reaches it through
// SSH with bitgem-miner-cli --attach. Both sides send lines of JSON: {"id":1,"do":"start","a":[]} and {"id":1,"ok":...}.

/// <summary>What the pages show about the pool that this engine mines in.</summary>
/// <param name="Others">Other members that the next pool block pays.</param>
/// <param name="Part">Part of each pool block for the own address, 0 to 1.</param>
/// <param name="Count">Own shares that count now; <paramref name="Newest"/> has the newest two.</param>
public sealed record PoolView(int Others, double Speed, double Part, int Count, List<ShareLine> Newest);
public sealed record ShareLine(long Height, long Time, bool Uncle);
public sealed record NamedOffer(PoolOffer Offer, string Name);

/// <summary>Everything that the window shows about an engine on another computer.</summary>
public sealed record EngineState
{
    public MiningState State { get; init; }
    public bool Wanted { get; init; }
    public double Speed { get; init; }
    public int Percent { get; init; }
    public double Elapsed { get; init; }
    public bool Connected { get; init; }
    public int Height { get; init; }
    public double Work { get; init; }
    public long Reward { get; init; }
    public double NetworkSpeed { get; init; }
    public string? Problem { get; init; }
    public uint? Nonce { get; init; }
    public string? Result { get; init; }
    public MinerData Data { get; init; } = new();
    public PoolView? Pool { get; init; }
    public List<NamedOffer> Offers { get; init; } = [];
    public bool? Reachable { get; init; }
    public int PoolPort { get; init; }
    public int Members { get; init; }
    public bool OwnRuns { get; init; }
    public int LimitNow { get; init; } = 100;
    public double RestLeft { get; init; }

    public ValidatorState Validator { get; init; }
    public JsonElement? Info { get; init; }
    public JsonElement? Stake { get; init; }
    public int StakeHeight { get; init; }
    public string? StakeProblem { get; init; }
    public bool Known { get; init; }
    public long? SentGem { get; init; }
    public int Adding { get; init; }
    public List<SignedBlock> Rows { get; init; } = [];
    public string? KeyId { get; init; }
    public string? KeyOwner { get; init; }

    public int Cores { get; init; } = 1;
    /// <summary>Of the whole computer, in MB.</summary>
    public long Memory { get; init; }
    public long MemoryUsed { get; init; }
    /// <summary>Hours that the computer is on.</summary>
    public int UpHours { get; init; }
    /// <summary>The engine has a password, and wallets.</summary>
    public bool HasLock { get; init; }
    public bool HasWallet { get; init; }
}

public sealed partial class MiningService
{
    private EngineLink? _far;
    private EngineState _seen = new();
    private long _logTotal, _logEpoch;

    /// <summary>The engine is on another computer, and this object only shows and controls it.</summary>
    public bool Remote => _far is not null;
    /// <summary>What it shows is true now: the engine is here, or the other computer answers.</summary>
    public bool Linked => _far is null || _far.Fresh;
    /// <summary>What to call the computer with the engine.</summary>
    public string Place => Remote ? "your VPS" : "this PC";
    public int Cores => Remote ? Math.Max(1, _seen.Cores) : Environment.ProcessorCount;
    /// <summary>The owner of the validator beside this service: its shares are no other member.</summary>
    public Func<string?> ValidatorOwner { get; set; } = () => null;
    public PoolView? View => Remote ? _seen.Pool : _pool is not { } p ? null : ViewOf(p);

    private PoolView ViewOf(PoolService p)
    {
        var shares = p.SharesOf(Data.Address);
        return new(p.OthersPaid(Data.Address, ValidatorOwner()), p.Speed, p.PartOf(Data.Address), shares.Count, [.. shares.Take(2).Select(s => new ShareLine(s.Height, s.Time, s.Uncle))]);
    }

    /// <summary>Sends a command to the other computer. False: the engine is here.</summary>
    private bool Tell(string what, params object?[] args)
    {
        if (_far is not { } far) return false;
        _ = far.TellAsync(what, args);
        return true;
    }

    /// <summary>From now on this only shows the other computer. Call it before the engine here begins.</summary>
    internal void GoFar(EngineLink link)
    {
        _far = link;
        ShowNothing();
    }

    /// <summary>No engine was seen yet.</summary>
    internal void ShowNothing()
    {
        _seen = new();
        Data = _seen.Data;
        _wanted = false;
        lock (_log) _log.Clear();
        Board.Show(null, null);
        ShowLost("Connecting to your VPS");
    }

    internal void ShowLost(string why) => (State, Speed, Connected, Problem) = (_wanted ? MiningState.Waiting : MiningState.Off, 0, false, why);

    internal void Show(EngineState s, IReadOnlyList<LogLine> lines, bool all)
    {
        _seen = s;
        Data = s.Data;
        (_wanted, State, Speed, Connected, Height, Work, Reward, NetworkSpeed, Problem) = (s.Wanted, s.State, s.Speed, s.Connected, s.Height, s.Work, s.Reward, s.NetworkSpeed, s.Problem);
        _net.Reached(Height);
        Board.Show([.. s.Offers.Select(o => (o.Offer, o.Name))], s.Reachable);
        ShowLog(lines, all);
    }

    internal void ShowLog(IReadOnlyList<LogLine> lines, bool all)
    {
        lock (_log)
        {
            if (all) _log.Clear();
            _log.AddRange(lines.Select(l => l with { At = l.At.ToLocalTime() }));
            if (_log.Count > LogSize) _log.RemoveRange(0, _log.Count - LogSize);
        }
    }

    /// <summary>The log as a file to open. The one of a VPS is written from what the window has.</summary>
    public string LogToOpen()
    {
        if (!Remote) return _logFile;
        var file = Path.Combine(Path.GetDirectoryName(_logFile)!, "vps-miner.log");
        try { File.WriteAllLines(file, Log.AsEnumerable().Reverse().Select(Format)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return file;
    }

    /// <summary>Whether to mine again after this computer was off.</summary>
    internal void GoOn(bool on) { Data.GoOn = on; Save(); }

    internal EngineState Snapshot(ValidatorService v)
    {
        var sample = Sample;
        var (memory, used, hours) = Computer();
        return new()
        {
            State = State, Wanted = Wanted, Speed = Speed, Percent = Percent, Elapsed = Elapsed.TotalSeconds, Connected = Connected, Height = Height, Work = Work, Reward = Reward, NetworkSpeed = NetworkSpeed, Problem = Problem,
            Nonce = sample?.Nonce, Result = sample?.Result, Data = Data, Pool = View, Offers = [.. Board.Open.Select(o => new NamedOffer(o.Offer, o.Name))], Reachable = Board.Reachable, PoolPort = PoolPortNow, Members = MembersNow, OwnRuns = OwnRuns, LimitNow = LimitNow, RestLeft = RestLeft,
            Validator = v.State, Info = v.Info, Stake = v.Stake, StakeHeight = v.Height, StakeProblem = v.Problem, Known = v.Known, SentGem = v.SentGem, Adding = v.Adding, Rows = [.. v.Rows], KeyId = v.KeyId, KeyOwner = v.Keys?.Owner,
            Cores = Environment.ProcessorCount, Memory = memory, MemoryUsed = used, UpHours = hours,
        };
    }

    /// <summary>Data as JSON, while nothing changes its lists.</summary>
    internal JsonObject SnapshotJson(ValidatorService v)
    {
        // The validator's lists have another lock; when one changes at this moment, the next try sees it whole.
        for (int i = 0; ; i++)
            try { lock (_lock) return JsonSerializer.SerializeToNode(Snapshot(v))!.AsObject(); }
            catch (InvalidOperationException) when (i < 5) { Thread.Sleep(5); }
    }

    internal (List<LogLine> Lines, bool All) LogSince(ref long epoch, ref long total)
    {
        lock (_log)
        {
            bool all = epoch != _logEpoch || _logTotal - total > _log.Count;
            List<LogLine> lines = [.. all ? _log : _log.TakeLast((int)(_logTotal - total))];
            (epoch, total) = (_logEpoch, _logTotal);
            return ([.. lines.Select(l => l with { At = l.At.ToUniversalTime() })], all);
        }
    }

    private static (long Memory, long Used, int Hours) Computer()
    {
        try
        {
            var m = File.ReadLines("/proc/meminfo").Take(3).Select(l => long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])).ToArray();
            return (m[0] / 1024, (m[0] - m[2]) / 1024, (int)(Environment.TickCount64 / 3_600_000));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException) { return (0, 0, 0); }
    }
}

public sealed partial class ValidatorService
{
    private EngineLink? _far;
    private string? _farId, _farOwner;
    private int _farAdding;

    public string? KeyId => _far is null ? Keys?.Id : _farId;

    /// <summary>The app only shows the validator of the other computer from now on.</summary>
    internal void GoFar(EngineLink link) { _far = link; Empty(); }

    internal void Empty()
    {
        (Keys, Info, Stake, State, Known, Problem, SentGem, _farId, _farOwner, _farAdding, _adding) = (null, null, null, ValidatorState.None, false, null, null, null, null, 0, null);
        lock (_sent) _rows = [];
        _lastReward = -1;
    }

    internal void Show(EngineState s)
    {
        (State, Info, Stake, Height, Problem, Known, SentGem) = (s.Validator, s.Info, s.Stake, s.StakeHeight, s.StakeProblem, s.Known, s.SentGem);
        net.Reached(Height);
        (_farId, _farOwner, _farAdding) = (s.KeyId, s.KeyOwner, s.Adding);
        lock (_sent) _rows = s.Rows;
    }
    internal void ShowLost(string why) => Problem = why;

    /// <summary>A key file that a person opened in the app.</summary>
    internal async Task TakeTextAsync(string text)
    {
        var file = KeyFile + ".sent";
        await _one.WaitAsync();
        try { WriteSecret(file, text); await PutAsync(file, false); }
        finally { File.Delete(file); _one.Release(); }
        _ = Task.Run(RoundAsync);
    }

    private static void WriteSecret(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Delete(file);
        var how = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var f = new FileStream(file, how);
        f.Write(Encoding.UTF8.GetBytes(text));
        f.Flush(true);
    }
}

/// <summary>The app's side: keeps one connection to the engine and asks it for news every second.</summary>
public sealed class EngineLink(Func<Process> open, Func<string, string> explain) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _open = new();
    private readonly SemaphoreSlim _write = new(1), _kick = new(0, 1);
    private Process? _process;
    private long _id, _told;
    private Task _loop = Task.CompletedTask;
    private string? _password;

    /// <summary>The engine answers, and its state was shown.</summary>
    public bool Fresh { get; private set; }
    public string? Problem { get; private set; }
    /// <summary>The version of the programs there.</summary>
    public string Version { get; private set; } = "";
    /// <summary>What is new. Without a state when the person has clicked meanwhile: the answer to that comes next.</summary>
    public Action<EngineState?, IReadOnlyList<LogLine>, bool> News { get; set; } = (_, _, _) => { };
    public Action<string> Lost { get; set; } = _ => { };
    /// <summary>The password was changed meanwhile: the person has to type it again.</summary>
    public Action Refused { get; set; } = () => { };

    /// <summary>The engine checks the password, not this app. It is kept in memory, for when the connection has to be made again.</summary>
    public async Task UnlockAsync(string password) { await CallAsync("lock.open", password); _password = password; }
    public async Task SetPasswordAsync(string old, string password) { await CallAsync("lock.set", old, password); _password = password; }

    /// <summary>Drops the connection and makes it anew at once.</summary>
    public void Renew(bool forget)
    {
        if (forget) _password = null;
        Fresh = false;
        try { if (_process is { HasExited: false } p) p.Kill(true); } catch (InvalidOperationException) { }
        Kick();
    }

    public void Begin() => _loop = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        int wait = 1;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var p = open();
                _process = p;
                var reading = ReadAsync(p);
                var errors = p.StandardError.ReadToEndAsync();
                try
                {
                    Version = (await CallAsync("hello")).GetProperty("version").GetString() ?? "";
                    if (_password is { } known) try { await CallAsync("lock.open", known); } catch (WalletException) { _password = null; Refused(); }
                    wait = 1;
                    JsonObject all = [];
                    while (!_stop.IsCancellationRequested)
                    {
                        var before = Interlocked.Read(ref _told);
                        var news = await CallAsync("state");
                        foreach (var part in news.GetProperty("changed").EnumerateObject()) all[part.Name] = JsonNode.Parse(part.Value.GetRawText());
                        var state = all.Deserialize<EngineState>()!;
                        News(before == Interlocked.Read(ref _told) || !Fresh ? state : null, news.GetProperty("log").Deserialize<List<LogLine>>()!, news.GetProperty("all").GetBoolean());
                        (Fresh, Problem) = (true, null);
                        await _kick.WaitAsync(1000, _stop.Token);
                    }
                }
                finally
                {
                    Fresh = false;
                    try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { }
                    await reading;
                    Problem = await errors is { } said && said.Trim().Length > 0 ? explain(said) : null;
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException or WalletException or RpcException or InvalidOperationException or JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException)
            {
                if (_stop.IsCancellationRequested) break;
                Problem ??= e is HttpRequestException ? explain("") : e.Message;
            }
            Lost(Problem ?? "The VPS does not answer");
            try { await _kick.WaitAsync(TimeSpan.FromSeconds(wait), _stop.Token); } catch (OperationCanceledException) { }
            wait = Math.Min(wait * 2, 20);
        }
    }

    private async Task ReadAsync(Process p)
    {
        try
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                JsonElement m;
                try { using var d = JsonDocument.Parse(line); m = d.RootElement.Clone(); } catch (JsonException) { continue; }
                if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("id", out var id) || !_open.TryRemove(id.GetInt64(), out var asked)) continue;
                if (m.TryGetProperty("ok", out var ok)) asked.TrySetResult(ok);
                else if (m.TryGetProperty("code", out var code)) asked.TrySetException(new RpcException(code.GetInt32(), m.GetProperty("error").GetString()!));
                else asked.TrySetException(new WalletException(m.GetProperty("error").GetString()!));
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
        foreach (var id in _open.Keys) if (_open.TryRemove(id, out var asked)) asked.TrySetException(new HttpRequestException("The connection to the VPS was lost."));
    }

    public Task<JsonElement> CallAsync(string what, params object?[] args) => CallAsync(what, default, args);

    /// <summary>Asks the engine. Throws <see cref="HttpRequestException"/> while it cannot be reached.</summary>
    public async Task<JsonElement> CallAsync(string what, CancellationToken stop, params object?[] args)
    {
        if (_process is not { } p) throw new HttpRequestException("The VPS is not connected.");
        var asked = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = Interlocked.Increment(ref _id);
        _open[id] = asked;
        try
        {
            await _write.WaitAsync(stop);
            try { await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["id"] = id, ["do"] = what, ["a"] = args })); await p.StandardInput.FlushAsync(CancellationToken.None); }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { throw new HttpRequestException("The VPS is not connected."); }
            finally { _write.Release(); }
            // A wallet that looks for its coins takes as long as it takes.
            return await (what == "rpc" || what.StartsWith("w.", StringComparison.Ordinal) ? asked.Task.WaitAsync(stop) : asked.Task.WaitAsync(TimeSpan.FromSeconds(45), stop));
        }
        catch (TimeoutException) { throw new HttpRequestException("The VPS does not answer."); }
        finally { _open.TryRemove(id, out _); }
    }

    /// <summary>A command without an answer; what came of it is in the next news.</summary>
    internal async Task TellAsync(string what, object?[] args)
    {
        Interlocked.Increment(ref _told);
        try { await CallAsync(what, args); }
        catch (Exception e) when (e is HttpRequestException or WalletException or RpcException or OperationCanceledException) { }
        Interlocked.Increment(ref _told);
        Kick();
    }

    /// <summary>Asks for news now.</summary>
    internal void Kick() { try { _kick.Release(); } catch (SemaphoreFullException) { } }

    public async Task CloseAsync()
    {
        _stop.Cancel();
        try { if (_process is { HasExited: false } p) p.Kill(true); } catch (InvalidOperationException) { }
        await _loop;
    }

    public void Dispose() { _stop.Cancel(); try { if (_process is { HasExited: false } p) p.Kill(true); } catch (InvalidOperationException) { } }
}

/// <summary>The other side, on the VPS: takes the commands of the app. It has the password and the wallets, and without the
/// password it only shows what goes on.</summary>
public sealed class EngineHost(MiningService mining, ValidatorService validator, Node node, AppLock door, MinerWallet wallet, string walletFolder, string socket, string version, Action quit)
{
    /// <summary>One connection of an app.</summary>
    private sealed class Session
    {
        public bool Open;
        /// <summary>The password was typed just now to change an address; it holds for one change.</summary>
        public DateTime MayChange;
        public MinerBond? Bond;
        public MinerAdd? Add;
        public void Close() { Bond?.Dispose(); Add?.Dispose(); (Bond, Add) = (null, null); }
    }

    private readonly SemaphoreSlim _tries = new(1);

    /// <summary>One try at a time, and a pause after a wrong one.</summary>
    private async Task CheckAsync(string password)
    {
        await _tries.WaitAsync();
        try { await door.OpenAsync(password); }
        catch (WalletException) { await Task.Delay(1000); throw; }
        finally { _tries.Release(); }
    }

    private static void Spend(Session s, string old, string now)
    {
        if (old.Length == 0 || old == now) return;
        if (DateTime.UtcNow > s.MayChange) throw new WalletException("Type the password of Bitgem Miner to change this address.");
        s.MayChange = default;
    }

    public async Task RunAsync(CancellationToken stop)
    {
        File.Delete(socket);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socket));
        // Only this user; its folder is closed to others as well.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(8);
        try { while (true) { var c = await listener.AcceptAsync(stop); _ = Task.Run(() => ServeAsync(c, stop), stop); } }
        catch (OperationCanceledException) { }
        finally { File.Delete(socket); }
    }

    /// <summary>Carries the terminal's input and output to the engine: what SSH starts.</summary>
    public static async Task AttachAsync(string socket)
    {
        using var c = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        // The service may be starting at this moment.
        for (int i = 0; ; i++)
            try { await c.ConnectAsync(new UnixDomainSocketEndPoint(socket)); break; }
            catch (SocketException) when (i < 40) { await Task.Delay(500); }
        using var s = new NetworkStream(c);
        using var output = Console.OpenStandardOutput();
        using var input = Console.OpenStandardInput();
        await Task.WhenAny(input.CopyToAsync(s), s.CopyToAsync(output));
    }

    private int _browsing;

    private async Task ServeAsync(Socket c, CancellationToken stop)
    {
        using var stream = new NetworkStream(c, true);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var write = new SemaphoreSlim(1);
        Dictionary<string, string> sent = [];
        long epoch = -1, total = 0;
        bool browsing = false;
        var session = new Session();
        async Task SendAsync(object o)
        {
            var line = JsonSerializer.SerializeToUtf8Bytes(o);
            await write.WaitAsync(CancellationToken.None);
            try { await stream.WriteAsync(line, CancellationToken.None); await stream.WriteAsync("\n"u8.ToArray(), CancellationToken.None); } finally { write.Release(); }
        }
        async Task AnswerAsync(long id, Func<Task<object?>> act)
        {
            object answer;
            try { answer = new Dictionary<string, object?> { ["id"] = id, ["ok"] = await act() }; }
            catch (RpcException e) { answer = new { id, code = e.Code, error = e.Message }; }
            catch (Exception e) when (e is not OutOfMemoryException) { answer = new { id, error = e is HttpRequestException ? "The Bitgem node on the VPS does not answer. Try again in a moment." : e.Message }; }
            try { await SendAsync(answer); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
        object News()
        {
            var changed = new JsonObject();
            var now = mining.SnapshotJson(validator);
            (now[nameof(EngineState.HasLock)], now[nameof(EngineState.HasWallet)]) = (door.Exists, wallet.Exists);
            foreach (var (name, value) in now)
            {
                var text = value?.ToJsonString() ?? "null";
                if (sent.TryGetValue(name, out var old) && old == text) continue;
                sent[name] = text;
                changed[name] = JsonNode.Parse(text);
            }
            var (lines, all) = mining.LogSince(ref epoch, ref total);
            return new { changed, log = lines, all };
        }
        try
        {
            while (await reader.ReadLineAsync(stop) is { } line)
            {
                JsonElement m;
                try { using var d = JsonDocument.Parse(line); m = d.RootElement.Clone(); } catch (JsonException) { break; }
                if (!m.TryGetProperty("id", out var n) || !m.TryGetProperty("do", out var name) || !m.TryGetProperty("a", out var a)) break;
                var (id, what) = (n.GetInt64(), name.GetString()!);
                if (!session.Open && what is not ("hello" or "state" or "browsing" or "lock.open" or "lock.set"))
                    await AnswerAsync(id, () => throw new WalletException("Type the password of Bitgem Miner first."));
                else if (what == "browsing")
                {
                    if (a[0].GetBoolean() != browsing) mining.Browsing = Interlocked.Add(ref _browsing, (browsing = !browsing) ? 1 : -1) > 0;
                    await AnswerAsync(id, () => Task.FromResult<object?>(true));
                }
                // What needs the node may take long and must not hold up the rest; everything else happens in order.
                else if (what == "rpc" || what.StartsWith("v.", StringComparison.Ordinal) || what.StartsWith("w.", StringComparison.Ordinal)) _ = Task.Run(() => AnswerAsync(id, () => SlowAsync(what, a, session, stop)), stop);
                else await AnswerAsync(id, async () => what == "state" ? News() : await QuickAsync(what, a, session));
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally { session.Close(); if (browsing) mining.Browsing = Interlocked.Decrement(ref _browsing) > 0; }
    }

    private async Task<object?> QuickAsync(string what, JsonElement a, Session session)
    {
        string Text(int i) => a[i].GetString() ?? "";
        switch (what)
        {
            case "hello": return new { version };
            case "start": mining.Start(); mining.GoOn(mining.Wanted); break;
            case "stop": mining.Stop(); mining.GoOn(false); break;
            case "mode": mining.SetMode((MineMode)a[0].GetInt32()); break;
            case "threads": mining.SetThreads((MineMode)a[0].GetInt32(), Math.Clamp(a[1].GetInt32(), 1, Environment.ProcessorCount)); break;
            case "cpu": mining.SetCpu(a[0].GetInt32()); break;
            case "rests": mining.SetRests(a[0].GetBoolean(), a[1].GetInt32(), a[2].GetInt32()); break;
            case "light": mining.SetLight(a[0].GetBoolean()); break;
            case "lock.open": await CheckAsync(Text(0)); session.Open = true; break;
            case "lock.allow": await CheckAsync(Text(0)); session.MayChange = DateTime.UtcNow.AddSeconds(30); break;
            case "lock.set":
                if (door.Exists) await CheckAsync(Text(0));
                door.Set(Text(1));
                session.Open = true;
                break;
            case "address": Spend(session, mining.Data.Address, Text(0)); mining.SetAddress(Text(0)); if (!mining.Wanted) mining.GoOn(false); break;
            case "redeem": mining.SetRedeem(Text(0), a[1].GetBoolean()); break;
            case "reward": Spend(session, mining.Data.Reward, Text(0)); mining.SetReward(Text(0)); break;
            case "name": mining.SetName(Text(0)); break;
            case "public": mining.SetPublic(a[0].GetBoolean()); break;
            case "fee": mining.SetPoolFee(a[0].GetInt32()); break;
            case "join":
                var offer = a[0].Deserialize<PoolOffer>()!;
                if (mining.Board.Open.All(o => o.Offer.Tag != offer.Tag)) throw new WalletException("This pool is not open any more.");
                mining.Join(offer, Text(1));
                break;
            case "quit": quit(); break;
            default: throw new WalletException("The engine on the VPS is older than this app. Press Update under Settings.");
        }
        return true;
    }

    private async Task<object?> SlowAsync(string what, JsonElement a, Session session, CancellationToken stop)
    {
        switch (what)
        {
            case "rpc":
                if (a[0].GetString() == "stop") throw new WalletException("The engine runs this node.");
                return await node.CallAsync(a[0].GetString()!, a[1].GetString(), stop, [.. a[2].EnumerateArray().Select(x => (object?)x)]);
            case "v.pause": await validator.PauseAsync(a[0].GetBoolean()); break;
            case "v.name": await validator.NameAsync(a[0].GetString()!); break;
            case "v.added": validator.Added(a[0].GetInt32()); break;
            case "v.open": await validator.TakeTextAsync(a[0].GetString()!); break;
            case "w.addresses": session.Close(); return (await wallet.AddressesAsync(a[0].GetString()!)).Select(w => new[] { w.Name, w.Address });
            case "w.add":
                session.Close();
                var secret = a[1].GetBytesFromBase64();
                try { return await wallet.AddAsync(a[0].GetString()!, secret, a[2].GetBoolean(), a[3].GetBoolean()); }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret); }
            case "w.bond":
                session.Close();
                var bond = session.Bond = await wallet.OpenAsync(a[0].GetString()!, a[1].Deserialize<ValidatorRequest>()!, stop);
                return new { bond.Wallet, bond.IsThere, bond.Fee };
            case "w.more":
                session.Close();
                var add = session.Add = await wallet.OpenAddAsync(a[0].GetString()!, a[1].GetString()!, a[2].GetString()!, a[3].GetInt32(), stop);
                return new { add.Wallet, add.Fee, add.After, add.Lock };
            case "w.go":
                if (session.Bond is { } b) await b.GoAsync(ValidatorHandover.KeyFile(walletFolder));
                else if (session.Add is { } m) await m.GoAsync();
                else throw new WalletException("The connection was lost meanwhile. Nothing was sent. Try again.");
                break;
            case "w.close": session.Close(); break;
            case "v.bond": return await validator.BondForPhoneAsync(Convert.FromHexString(a[0].GetString()!), Convert.FromHexString(a[1].GetString()!), a[2].Deserialize<ValidatorRequest>()!);
            case "v.seeds": await validator.TakeSeedsAsync(Convert.FromHexString(a[0].GetString()!), Convert.FromHexString(a[1].GetString()!), a[2].GetString()!, a[3].GetBoolean()); break;
            default: throw new WalletException("The engine on the VPS is older than this app. Press Update under Settings.");
        }
        return true;
    }
}
