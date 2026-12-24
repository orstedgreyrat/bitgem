// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Bitgem Miner without a window, for Linux, servers and scripts. Same engine, same rules and the same
// "Mine together" as the app; the log goes to the terminal and to miner.log.

using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using Bitgem.Wallet;

const string Help = """
Bitgem Miner (command line)

  bitgem-miner-cli --address <GEM address> [options]

  --address <a>       where the rewards go; remembered for the next start
  --threads <n>       how many threads mine (remembered)
  --together          mine together: the pool without a server, no fee
  --join <v>          mine in the pool of a validator: its name or id (remembered)
  --public-pool <fee> open the pool of the validator here to everybody, for 0 to 5 percent; needs --validator-file
  --validator-file <f> the validator.json of that validator; only one computer may sign with it, this program never signs blocks
  --alone             mine alone (remembered, the default)
  --network <n>       main (default), test or practice
  --data <folder>     where the node, miner.json and miner.log are kept
  --programs <folder> where bitgemd and bitgem-miner are (default: next to this program, or ./node)
  --pool-port <p>     port of the pool (default 24446 main, 34446 test, 44446 practice)
  --pool-peer <h:p>   a member to connect to; may be given more than once
  --node-peer <h[:p]> a Bitgem node to connect to (test or main network); may be given more than once
  --listen            let other computers connect to this node (port 34444 test, 24444 main; open it in the firewall)
  --serve             the engine of Bitgem Miner VPS: waits for the commands of the app (Linux)
  --attach            connects this terminal to that engine; the app does it through SSH
  --light             256 MB instead of 2.3 GB of memory, about 10 times slower (for tests)
  --help              this text

Stop with Ctrl+C. The practice network has no connections to other computers.
""";

// Numbers as 1,234.5 everywhere; the program needs no language data, which small Linux systems may lack.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = System.Text.Encoding.UTF8;
var a = args.ToList();
string? Value(string name)
{
    int i = a.IndexOf(name);
    if (i < 0) return null;
    if (i + 1 >= a.Count) throw new ArgumentException($"{name} needs a value");
    var v = a[i + 1];
    a.RemoveRange(i, 2);
    return v;
}
bool Flag(string name) => a.Remove(name);
List<string> Values(string name) { var all = new List<string>(); while (Value(name) is { } v) all.Add(v); return all; }

try
{
    if (Flag("--help") || Flag("-h")) { Console.WriteLine(Help); return 0; }
    var net = (Value("--network") ?? Network.Default.Chain) switch
    {
        "practice" or "local" or "regtest" => Network.Local,
        "test" => Network.Test,
        "main" => Network.Main,
        var n => throw new ArgumentException($"Unknown network: {n}"),
    };
    var data = Path.GetFullPath(Value("--data") ?? (OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bitgem Miner CLI")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bitgem-miner")));
    var socket = Path.Combine(data, "control.sock");
    if (Flag("--attach")) { await EngineHost.AttachAsync(socket); return 0; }
    bool serve = Flag("--serve");
    var exe = OperatingSystem.IsWindows() ? ".exe" : "";
    var programs = Value("--programs") ?? new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "node") }.FirstOrDefault(d => File.Exists(Path.Combine(d, "bitgemd" + exe))) ?? AppContext.BaseDirectory;
    var address = Value("--address");
    var threads = Value("--threads");
    bool together = Flag("--together"), alone = Flag("--alone"), light = Flag("--light");
    var poolPort = Value("--pool-port");
    var (join, publicPool, validatorFile) = (Value("--join"), Value("--public-pool"), Value("--validator-file"));
    var peers = Values("--pool-peer");
    var nodePeers = Values("--node-peer");
    bool listen = Flag("--listen");
    var work = Value("--practice-work"); // only for tests: an easier practice block
    if (a.Count > 0) throw new ArgumentException($"Unknown option: {a[0]}");
    if (new[] { together, alone, join is not null, publicPool is not null }.Count(x => x) > 1) throw new ArgumentException("Only one of --together, --alone, --join and --public-pool.");
    if (publicPool is null != validatorFile is null) throw new ArgumentException("--public-pool and --validator-file belong together.");
    int fee = 0;
    if (publicPool is not null && (!int.TryParse(publicPool, out fee) || fee is < 0 or > PoolOffer.MaxFee)) throw new ArgumentException($"--public-pool: 0 to {PoolOffer.MaxFee}");
    foreach (var p in new[] { "bitgemd", "bitgem-miner" })
        if (!File.Exists(Path.Combine(programs, p + exe))) throw new ArgumentException($"{p}{exe} is not in {programs}. Use --programs.");

    // The signatures of the pools of validators.
    var keys = new[] { programs, AppContext.BaseDirectory }.Select(d => Path.Combine(d, OperatingSystem.IsWindows() ? "bitgem-keys.dll" : "bitgem-keys.so")).FirstOrDefault(File.Exists);
    NativeLibrary.SetDllImportResolver(typeof(Mldsa).Assembly, (name, _, _) => name == "bitgem-keys" && keys is not null ? NativeLibrary.Load(keys) : 0);
    if (keys is null && (join ?? publicPool) is not null) throw new ArgumentException($"bitgem-keys is not in {programs}. Pools of validators need it.");

    Directory.CreateDirectory(data);
    using var single = Lock(Path.Combine(data, "miner.lock"));
    if (single is null) { Console.Error.WriteLine($"Another Bitgem Miner already uses {data}."); return 1; }

    if (net.Practice && (nodePeers.Count > 0 || listen)) throw new ArgumentException("The practice network stays on this computer. Use --network test.");
    var node = new Node(Path.Combine(programs, "bitgemd" + exe), Path.Combine(data, net.Practice ? "practice" : net.Chain, "node"), net) { AddNodes = nodePeers, Listen = listen || serve && !net.Practice && Free(net.Hrp == Network.Test.Hrp ? 34444 : 24444) ? true : null };
    MiningService? made = null;
    using var mining = made = new MiningService(node, net, Path.Combine(programs, "bitgem-miner" + exe), Path.Combine(data, "miner.json"), () => made?.Data.Tor == true, Power.LinuxOnBattery,
        net.Practice && int.TryParse(work, out var w) && w > 0 ? w : MiningService.PracticeWork)
    {
        LightEngine = light,
        PoolPort = int.TryParse(poolPort, out var pp) ? pp : null,
    };
    mining.Logged += l => { lock (Help) { Console.ForegroundColor = l.Good ? ConsoleColor.Green : ConsoleColor.Gray; Console.WriteLine($"{l.At:HH:mm:ss}  {l.Text}"); Console.ResetColor(); } };
    if (serve) return await ServeAsync(node, mining, data, net, socket);
    if (address is not null) mining.SetAddress(address);
    if (mining.Data.Address.Length == 0) throw new ArgumentException("Where should the rewards go? Give --address <GEM address>.");
    if (together || alone) mining.SetMode(together ? MineMode.Together : MineMode.Alone);
    PoolKey? poolKey = null;
    ValidatorKeys? validator = null;
    if (validatorFile is not null)
    {
        validator = ValidatorKeys.Load(validatorFile, net);
        mining.OwnPool = () => poolKey;
        mining.SetPoolFee(fee);
        mining.SetPublic(true);
        mining.SetMode(MineMode.Validator);
    }
    if (join is not null) mining.SetMode(MineMode.Pool); // when it was joined before
    if (keys is null) Console.Error.WriteLine("bitgem-keys is missing: this miner cannot pass on the pools of validators.");
    if (threads is not null) mining.SetThreads(join is not null ? MineMode.Pool : mining.Mode, int.TryParse(threads, out var t) && t >= 1 && t <= Environment.ProcessorCount ? t : throw new ArgumentException($"--threads: 1 to {Environment.ProcessorCount}"));
    if (peers.Count > 0) { mining.Data.PoolPeers = [.. mining.Data.PoolPeers.Union(peers)]; mining.Save(); }

    Console.WriteLine($"Bitgem Miner · {(net.Practice ? "practice network" : net.Chain + " network")} · {mining.Threads} of {Environment.ProcessorCount} threads · {mining.Mode switch { MineMode.Together => "mining together", MineMode.Pool => "mining in a pool", MineMode.Validator => "pool of a validator", _ => "mining alone" }} · data in {data}");
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; stop.Cancel(); });
    mining.Begin();
    bool Is(string name, PoolOffer o) => name.Equals(join, StringComparison.OrdinalIgnoreCase) || o.Validator == join;
    // Looks for the pool first, so that nothing is mined elsewhere.
    bool searching = join is not null && !(mining.Data.Pool is { } known && Is(mining.Data.PoolName, known));
    if (searching) { Console.WriteLine($"Looking for the pool of {join}"); mining.Browsing = true; } else mining.Start();
    var (last, asked) = (DateTime.UtcNow, DateTime.MinValue);
    try
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(1000, stop.Token);
            if (searching && mining.Board.Open.FirstOrDefault(o => Is(o.Name, o.Offer)) is { Offer: not null } found)
            {
                (searching, mining.Browsing) = (false, false);
                Console.WriteLine($"Found it: fee {found.Offer.Fee}%, {found.Offer.Members} members");
                mining.Join(found.Offer, found.Name);
                mining.Start();
            }
            if (validator is not null && DateTime.UtcNow - asked > TimeSpan.FromSeconds(30))
            {
                asked = DateTime.UtcNow;
                try
                {
                    var v = await mining.NodeAsync("getvalidator", validator.Id);
                    bool locked = v.TryGetProperty("end", out _) && !v.GetProperty("removed").GetBoolean() && v.GetProperty("exit").GetInt32() == 0;
                    if (locked && poolKey is null) mining.ProofAddress = () => v.GetProperty("owner").GetString();
                    poolKey = locked ? new(validator.Seed, validator.Id, v.GetProperty("rewardaddress").GetString()!) : null;
                    var (members, state, _) = PoolLook.Own(mining);
                    Console.WriteLine($"Pool: {state} · {members}");
                }
                catch (Exception e) when (e is HttpRequestException or IOException or RpcException or UnauthorizedAccessException) { }
            }
            if (mining.Problem is { } p && DateTime.UtcNow - last > TimeSpan.FromSeconds(30)) { last = DateTime.UtcNow; Console.Error.WriteLine(p); }
        }
    }
    catch (OperationCanceledException) { }
    Console.WriteLine("Stopping…");
    await mining.CloseAsync();
    if (node.Own) await node.StopAsync();
    node.Dispose();
    Console.WriteLine($"Stopped. Found {mining.Blocks.Count} block{(mining.Blocks.Count == 1 ? "" : "s")} in all, see {mining.LogFile}.");
    return 0;
}
catch (Exception e) when (e is ArgumentException or WalletException)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("bitgem-miner-cli --help shows the options.");
    return 2;
}

// The engine for the app on another computer. The service starts it again after "quit" and after an update.
static async Task<int> ServeAsync(Node node, MiningService mining, string data, Network net, string socket)
{
    var door = new AppLock(Path.Combine(data, "miner-lock.json"));
    var place = Path.Combine(data, "validator", net.Practice ? "practice" : net.Chain);
    var validator = new ValidatorService(place, place, net, mining.NodeAsync, mining.Note, () => mining.Works);
    (mining.ProofAddress, mining.OwnPool, mining.ValidatorOwner) = (() => validator.ProofAddress, () => validator.PoolKey, () => validator.Owner);
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; stop.Cancel(); });
    var file = Path.Combine(AppContext.BaseDirectory, "version");
    var host = new EngineHost(mining, validator, node, door, new MinerWallet(place, node, net), place, socket, File.Exists(file) ? File.ReadAllText(file).Trim() : "", stop.Cancel);
    mining.Begin();
    validator.Begin();
    if (mining.Data.GoOn) mining.Start();
    await host.RunAsync(stop.Token);
    await validator.CloseAsync();
    await mining.CloseAsync();
    node.Dispose();
    return 0;
}

static bool Free(int port)
{
    try { using var l = new System.Net.Sockets.TcpListener(IPAddress.Any, port); l.Start(); return true; }
    catch (System.Net.Sockets.SocketException) { return false; }
}

static FileStream? Lock(string file)
{
    try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
    catch (IOException) { return null; }
}
