// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Bitgem Validator: signs the hourly checkpoints of a validator (docs/FINALITY.md), next to a
// running node. Its keys stay in validator.json in the data folder; the seeds are never shown.

using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Bitgem.Wallet;

const string Help = """
Bitgem Validator

  bitgem-validator init  --network <n> --data <folder>
      makes the validator key and the key that pays the bond and the seal fees,
      and shows the address to send GEM to (the bond plus a little for fees)
  bitgem-validator bond  --network <n> --data <folder> [--amount 10000] [--commission 5] [--days 30|180|365] [--no-renew] [--name <name>]
      locks the bond from that address; tickets can then be delegated to the validator
  bitgem-validator run   --network <n> --data <folder>
      signs every checkpoint while it runs; stop with Ctrl+C
  bitgem-validator name  --network <n> --data <folder> --name "Emerald Node"
      gives the validator a name, which wallets show (letters, digits, spaces, dashes)
  bitgem-validator renew | stoprenewing | redeem  --network <n> --data <folder>
      the bond locks again at its end unless that is stopped, at the latest 7 days before it. To redeem takes
      7 days, and before the end of the lock 5% of the bond. A validator must also mine: let the miner on this
      computer pay to the validator's address, a block or pool block at least every 7 days
  bitgem-validator takeback --network <n> --data <folder> --to <GEM address>
      once the bond is free: the bond, its reward and what is left of the fee money
  bitgem-validator status --network <n> --data <folder>

  --network <n>   test, main or regtest
  --data <folder> holds validator.json (keep it safe, never share it) and validator.log
  --node <folder> data folder of the node, for its port and cookie (default: ~/.bitgem)
  --rpc <url>     the node's address (default: http://127.0.0.1:<port of the network>/)

The validator must sign with one program only: a copy of validator.json on two machines can sign
two blocks of one checkpoint, and that takes away its place and its unpaid reward.
""";

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = Encoding.UTF8;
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

try
{
    if (a.Count == 0 || a.Remove("--help") || a.Remove("-h")) { Console.WriteLine(Help); return 0; }
    var (net, port) = (Value("--network") ?? "test") switch
    {
        "test" => (Network.Test, 34443),
        "main" => (Network.Main, 24443),
        "regtest" or "local" => (Network.Local, 24543),
        var n => throw new ArgumentException($"Unknown network: {n}"),
    };
    var data = Path.GetFullPath(Value("--data") ?? throw new ArgumentException("--data <folder> is needed"));
    var nodeData = Value("--node") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsWindows() ? "AppData/Roaming/Bitgem" : ".bitgem");
    var rpc = Value("--rpc");
    var amount = decimal.Parse(Value("--amount") ?? "10000");
    var commission = decimal.Parse(Value("--commission") ?? "5");
    var days = int.Parse(Value("--days") ?? "30");
    var renews = !a.Remove("--no-renew");
    var newName = Value("--name");
    var payTo = Value("--to");
    if (a.Count != 1 || a[0].StartsWith("--")) throw new ArgumentException(a.Count == 0 ? "Which command: init, bond, run, name, renew, stoprenewing, redeem, takeback or status?" : $"Unknown option: {a.First(x => x != a[0] || a.Count == 1)}");
    var command = a[0];
    Directory.CreateDirectory(data);
    var keysFile = Path.Combine(data, "validator.json");
    var log = Path.Combine(data, "validator.log");
    void Say(string s)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {s}";
        Console.WriteLine(line);
        File.AppendAllText(log, line + "\n");
    }

    if (command == "init")
    {
        var k = ValidatorKeys.Create(keysFile, net);
        Console.WriteLine($"Validator id:  {k.Id}");
        Console.WriteLine($"Send GEM to:   {k.Address}");
        Console.WriteLine($"The bond is at least 10,000 GEM; add about 10 GEM for the fees of a month of seals.");
        Console.WriteLine($"Keep {keysFile} safe and on this machine only.");
        return 0;
    }

    var key = ValidatorKeys.Load(keysFile, net);
    var node = new Rpc(rpc ?? $"http://127.0.0.1:{port}/", Path.Combine(nodeData, net.Folder, ".cookie"));

    if (command == "status")
    {
        var info = await node.Call("getstakeinfo");
        var me = (await node.Call("listvalidators")).EnumerateArray().FirstOrDefault(v => v.GetProperty("id").GetString() == key.Id);
        Console.WriteLine($"Validator {key.Id}");
        Console.WriteLine($"Fee address {key.Address}: {Amount.Format(await key.BalanceAsync(node.Call))} GEM");
        Console.WriteLine(me.ValueKind == JsonValueKind.Undefined ? "No bond yet." : me.ToString());
        Console.WriteLine(info.ToString());
        return 0;
    }

    if (command == "bond")
    {
        var lockOrs = (long)(amount * 100_000_000m);
        var made = await node.Call("makebond", amount, commission, key.Address, key.Seed, days, 0, renews);
        List<byte[]> scripts = [Script(made, "lock"), Script(made, "record")];
        if (newName is not null)
        {
            if (ValidatorService.NameProblem(newName) is { } wrong) throw new ArgumentException(wrong);
            scripts.Add(Script(await node.Call("makename", key.Seed, newName), "record"));
        }
        var id = await key.PayAsync(node.Call, lockOrs, [.. scripts]);
        Say($"Bond of {amount:N0} GEM sent in {id}. It counts in the next checkpoint after one day.");
        return 0;
    }

    if (command == "name")
    {
        var name = newName ?? throw new ArgumentException("--name <name> is needed");
        if (ValidatorService.NameProblem(name) is { } wrong) throw new ArgumentException(wrong);
        Say($"Name \"{name}\" sent in {await key.PayAsync(node.Call, 0, Script(await node.Call("makename", key.Seed, name), "record"))}. Wallets show it after the next block.");
        return 0;
    }

    if (command is "renew" or "stoprenewing" or "redeem")
    {
        Say($"Order to {command} sent in {await key.PayAsync(node.Call, 0, Script(await node.Call("makebondorder", key.Id, command), "record"))}. It holds from the next block.");
        return 0;
    }

    if (command == "takeback")
    {
        var to = payTo ?? throw new ArgumentException("--to <GEM address> is needed");
        var v = await node.Call("getvalidator", key.Id);
        if (!v.TryGetProperty("end", out _)) throw new ArgumentException("There is no bond.");
        var (id, value) = await key.TakeBackAsync(node.Call, v, to);
        Say($"Bond taken back: {Amount.Format(value)} GEM to {to} in {id}");
        return 0;
    }

    if (command != "run") throw new ArgumentException($"Unknown command: {command}");
    Say($"Validator {key.Id} signs checkpoints on the {net.Chain} network");
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, s => { s.Cancel = true; stop.Cancel(); });
    string last = "";
    var sent = new Dictionary<int, DateTime>();
    while (!stop.IsCancellationRequested)
    {
        try
        {
            var seal = await node.Call("makeseal", key.Seed);
            var status = seal.GetProperty("status").GetString()!;
            if (status == "sign")
            {
                int h = seal.GetProperty("height").GetInt32();
                var hash = seal.GetProperty("hash").GetString()!;
                // Never two blocks of one checkpoint: after a reorganisation the block at h may differ.
                if (key.Signed(h) is { } before && before != hash) status = $"not signed: block {h} changed after it was signed";
                else if (sent.TryGetValue(h, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(30)) status = "waiting for the seal to be mined";
                else
                {
                    key.Remember(h, hash);
                    var id = await key.PayAsync(node.Call, 0, Script(seal, "record"));
                    sent[h] = DateTime.UtcNow;
                    status = $"sealed checkpoint {h} in {id}";
                }
            }
            if (status != last) { Say(status); last = status; }
        }
        catch (Exception e) when (e is HttpRequestException or RpcException or WalletException or IOException)
        {
            var s = "Problem: " + e.Message;
            if (s != last) { Say(s); last = s; }
        }
        try { await Task.Delay(TimeSpan.FromSeconds(20), stop.Token); } catch (OperationCanceledException) { }
    }
    Say("Stopped");
    return 0;
}
catch (Exception e) when (e is ArgumentException or WalletException or RpcException or FormatException or HttpRequestException)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

static byte[] Script(JsonElement made, string name) => Convert.FromHexString(made.GetProperty(name).GetString()!);

/// <summary>JSON-RPC to the node with its cookie.</summary>
sealed class Rpc(string url, string cookieFile)
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(60) };
    public async Task<JsonElement> Call(string method, params object?[] args)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "") { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "1.0", id = 1, method, @params = args }), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(File.ReadAllText(cookieFile).Trim())));
        using var r = await _http.SendAsync(req);
        var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        if (j.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null) throw new RpcException(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!);
        return j.GetProperty("result").Clone();
    }
}
