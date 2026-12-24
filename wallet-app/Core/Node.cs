// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Bitgem.Wallet;

public sealed class RpcException(int code, string message) : Exception(message) { public int Code => code; }

/// <summary>The Bitgem node (bitgemd) that runs behind the app, and calls to it. It never sees a secret key.</summary>
public sealed class Node(string program, string dataFolder, Network net) : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private Process? _process;
    private int _port;
    private int _id;
    private string PortFile => Path.Combine(dataFolder, "wallet-app.port");
    private string CookieFile => Path.Combine(dataFolder, net.Folder, ".cookie");
    public string LogFile => Path.Combine(dataFolder, net.Folder, "debug.log");
    public bool Tor { get; private set; }
    public string WalletFolder(string id) => Path.Combine(dataFolder, net.Folder, "wallets", id);

    /// <summary>Whether this object started the node that runs now.</summary>
    /// <summary>Set while the engine runs on a VPS: calls go to the node there.</summary>
    public Func<string, string?, CancellationToken, object?[], Task<JsonElement>>? Far { get; set; }
    public bool Own => _process is { HasExited: false };

    /// <summary>Nodes to connect to (host or host:port), as -addnode. Bitgem has no seed nodes yet, so on the test network
    /// somebody has to name one. They can also be written in bitgem.conf in the data folder, as in Bitcoin.</summary>
    public List<string> AddNodes { get; set; } = [];
    /// <summary>The public test node. Its name follows the test computer when that gets a new address.</summary>
    public const string TestNode = "testnet.bitgem.org";
    /// <summary>Accept connections from other computers (port 34444 test, 24444 main). Null: as bitgem.conf says, else no.</summary>
    public bool? Listen { get; set; }
    /// <summary>Keep every block (explorers). Otherwise the node keeps about one year of blocks and the monthly balance lists (-keepyear).</summary>
    public bool Archive { get; set; }
    public string ConfigFile => Path.Combine(dataFolder, "bitgem.conf");
    /// <summary>Whether a node has these files open, also one that is only starting or stopping.</summary>
    public bool InUse => Locked(Path.Combine(dataFolder, net.Folder, ".lock"));

    /// <summary>Use the node that already runs on these files, whichever app started it. False: there is none that answers.</summary>
    public async Task<bool> JoinAsync(CancellationToken stop = default) => File.Exists(PortFile) && File.Exists(CookieFile) && int.TryParse(File.ReadAllText(PortFile), out _port) && await AnswersAsync(stop);

    public async Task StartAsync(bool tor, CancellationToken stop = default)
    {
        Directory.CreateDirectory(dataFolder);
        Tor = tor;
        // Bitgem Miner may be starting a node at this moment.
        for (int i = 0; i < 100 && InUse && !await JoinAsync(stop); i++) await Task.Delay(200, stop);
        // That one, or a node that kept running after the app was closed by force, does not have the settings of this app.
        if (await JoinAsync(stop)) await StopAsync();
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); _port = ((IPEndPoint)l.LocalEndpoint).Port; }
        if (File.Exists(CookieFile)) File.Delete(CookieFile);
        File.WriteAllText(PortFile, _port.ToString());
        var info = new ProcessStartInfo(program) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(program)! };
        // The node only keeps lists of addresses to watch, which the app can always make again. So it need not wait for the disk after each one.
        foreach (var a in new[] { $"-chain={net.Chain}", $"-datadir={dataFolder}", "-server=1", $"-rpcport={_port}", "-rpcbind=127.0.0.1", "-rpcallowip=127.0.0.1", "-printtoconsole=0", "-unsafesqlitesync=1" }) info.ArgumentList.Add(a);
        // Not listening is the default: a wallet on a home computer then opens no port. A computer that others connect to
        // says so with Listen or listen=1 in bitgem.conf.
        if (net.Practice || Listen == false || Listen is null && !ConfigSays("listen")) info.ArgumentList.Add("-listen=0");
        else if (Listen == true) info.ArgumentList.Add("-listen=1");
        if (!net.Practice) foreach (var n in AddNodes) info.ArgumentList.Add("-addnode=" + n.Trim());
        // The node has no seeds yet, so a fresh download would find nobody. On the test network it always asks the public test node.
        if (net.Hrp == Network.Test.Hrp && !AddNodes.Any(n => n.Trim().StartsWith(TestNode, StringComparison.OrdinalIgnoreCase))) info.ArgumentList.Add("-addnode=" + TestNode);
        if (tor) { info.ArgumentList.Add("-proxy=127.0.0.1:9050"); info.ArgumentList.Add("-proxyrandomize=1"); }
        // Room in every block template for the coinbase of Mine together: up to 2,000 outputs, about 86 KB (docs/POOL.md). The node keeps it in bytes too, for the size limit.
        info.ArgumentList.Add("-blockreservedweight=100000");
        if (Archive) info.ArgumentList.Add("-keepyear=0");
        _process = Process.Start(info) ?? throw new WalletException("The Bitgem node did not start.");
        // The node names the reason there when it cannot start.
        string? reason = null;
        _process.ErrorDataReceived += (_, e) => { if (e.Data?.Trim() is { Length: > 0 } line) reason ??= line; };
        _process.BeginErrorReadLine();
        while (!await AnswersAsync(stop))
        {
            if (_process.HasExited)
            {
                await _process.WaitForExitAsync(stop); // until its last line is read
                throw new WalletException($"The Bitgem node stopped while starting: {reason?.TrimEnd('.') ?? "no reason given"}. See {LogFile}");
            }
            await Task.Delay(150, stop);
        }
    }

    /// <summary>Whether bitgem.conf sets this option, in any section.</summary>
    private bool ConfigSays(string option)
    {
        if (!File.Exists(ConfigFile)) return false;
        return File.ReadLines(ConfigFile).Select(l => l.Split('#')[0].Trim()).Any(l => l.StartsWith(option + "=", StringComparison.Ordinal) || l.StartsWith(option + " =", StringComparison.Ordinal));
    }

    private async Task<bool> AnswersAsync(CancellationToken stop)
    {
        try { await CallAsync("getblockcount", null, stop); return true; }
        catch (RpcException) { return false; } // still loading
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task StopAsync()
    {
        try { await CallAsync("stop"); } catch (Exception e) when (e is HttpRequestException or IOException or RpcException or UnauthorizedAccessException) { }
        if (_process is { } p)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await p.WaitForExitAsync(limit.Token); } catch (OperationCanceledException) { p.Kill(); }
            p.Dispose();
            _process = null;
        }
        else
        {
            // A node from an earlier run: it holds this file until it has closed.
            for (int i = 0; i < 600 && InUse; i++) await Task.Delay(100);
        }
    }

    private static bool Locked(string file)
    {
        // On Windows the node opens the file for itself alone. On Linux it holds a lock on the file (fcntl),
        // which opening the file does not see; FileStream.Lock uses that kind of lock there.
        if (OperatingSystem.IsLinux())
        {
            try
            {
                using var f = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                f.Lock(0, 1);
                f.Unlock(0, 1);
                return false;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (IOException) { return true; }
        }
        try { using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    public Task<JsonElement> CallAsync(string method, params object?[] args) => CallAsync(method, null, default, args);

    public async Task<JsonElement> CallAsync(string method, string? wallet, CancellationToken stop, params object?[] args)
    {
        if (Far is { } far) return await far(method, wallet, stop, args);
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = Interlocked.Increment(ref _id), method, @params = args });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/{(wallet is null ? "" : "wallet/" + wallet)}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        string cookie;
        using (var f = new StreamReader(new FileStream(CookieFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) cookie = await f.ReadToEndAsync(stop);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(cookie)));
        using var res = await _http.SendAsync(req, stop);
        var text = await res.Content.ReadAsStringAsync(stop);
        if (text.Length == 0) throw new HttpRequestException($"The node answered {(int)res.StatusCode}");
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object) throw new RpcException(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!);
        return doc.RootElement.GetProperty("result").Clone();
    }

    public void Dispose() { _http.Dispose(); _process?.Dispose(); }
}
