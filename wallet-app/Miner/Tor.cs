// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Bitgem.Miner;

/// <summary>Tor for this app: finds one that runs already, or downloads the newest Tor Expert Bundle from the Tor Project,
/// installs it in the folder of this app and runs it while it is wanted.</summary>
public sealed partial class TorService(string folder) : IDisposable
{
    public const int Port = 9050;
    private const string Site = "https://dist.torproject.org/torbrowser/";
    private readonly string _install = Path.Combine(folder, "tor"), _data = Path.Combine(folder, "tor-data");
    private Process? _process;

    public string Program => Path.Combine(_install, "tor", Exe);
    private static string Exe => OperatingSystem.IsWindows() ? "tor.exe" : "tor";
    private static string Platform => OperatingSystem.IsWindows() ? "windows" : "linux";
    public bool Installed => File.Exists(Program);
    /// <summary>Whether the Tor of this app runs.</summary>
    public bool Own => _process is { HasExited: false };

    /// <summary>Whether something answers on the Tor port of this computer.</summary>
    public static async Task<bool> RunningAsync()
    {
        using var c = new TcpClient();
        try { await c.ConnectAsync("127.0.0.1", Port).WaitAsync(TimeSpan.FromSeconds(2)); return true; }
        catch (Exception e) when (e is SocketException or TimeoutException) { return false; }
    }

    [GeneratedRegex(@"href=""(\d+(?:\.\d+)+)/""")] private static partial Regex VersionLink();

    /// <summary>Downloads the newest Tor Expert Bundle for this system, checks it against the checksum list of the Tor Project and installs it.
    /// <paramref name="progress"/> gets the part done, from 0 to 1.</summary>
    public async Task InstallAsync(IProgress<double> progress, CancellationToken stop = default)
    {
        try { await DownloadAsync(progress, stop); }
        catch
        {
            // Leave nothing half done behind.
            foreach (var part in Directory.Exists(folder) ? Directory.GetFiles(folder, "tor-expert-bundle-*.part") : []) File.Delete(part);
            if (Directory.Exists(_install + ".new")) Directory.Delete(_install + ".new", true);
            throw;
        }
    }

    private static HttpClient Http()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BitgemMiner");
        return http;
    }

    /// <summary>The newest release on the download page that has a Tor for this system: its number, file name and checksum.</summary>
    private static async Task<(string Version, string Name, string Sha)> NewestAsync(HttpClient http, CancellationToken stop)
    {
        var index = await http.GetStringAsync(Site, stop);
        var versions = VersionLink().Matches(index).Select(m => m.Groups[1].Value).Distinct().OrderByDescending(System.Version.Parse).ToList();
        if (versions.Count == 0) throw new IOException("The Tor download page has no versions.");
        foreach (var version in versions.Take(3))
        {
            var name = $"tor-expert-bundle-{Platform}-x86_64-{version}.tar.gz";
            string sums;
            try { sums = await http.GetStringAsync($"{Site}{version}/sha256sums-signed-build.txt", stop); }
            catch (HttpRequestException) { continue; }
            var line = sums.Split('\n').FirstOrDefault(l => l.TrimEnd().EndsWith("  " + name));
            if (line is not null) return (version, name, line[..64]);
        }
        throw new IOException("No Tor for this system was found on the Tor Project download page.");
    }

    /// <summary>The release that is installed, such as 16.0.4, or null.</summary>
    public string? Release => Installed && File.Exists(Path.Combine(_install, "release.txt")) ? File.ReadAllText(Path.Combine(_install, "release.txt")).Trim() : null;

    /// <summary>The number of a newer release on the Tor Project download page, or null when the installed one is the newest.</summary>
    public async Task<string?> UpdateAsync(CancellationToken stop = default)
    {
        using var http = Http();
        var newest = (await NewestAsync(http, stop)).Version;
        return Release is { } have && System.Version.TryParse(have, out var h) && System.Version.Parse(newest) <= h ? null : newest;
    }

    private async Task DownloadAsync(IProgress<double> progress, CancellationToken stop)
    {
        using var http = Http();
        var (version, name, expected) = await NewestAsync(http, stop);
        {
            // A download that already passed the check is used again, not downloaded once more.
            var file = Path.Combine(folder, name);
            Directory.CreateDirectory(folder);
            if (File.Exists(file))
            {
                string kept;
                await using (var f = File.OpenRead(file)) kept = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, stop));
                if (kept == expected) { progress.Report(1); await UnpackAsync(file, version, stop); return; }
                File.Delete(file);
            }
            var part = file + ".part";
            using (var answer = await http.GetAsync($"{Site}{version}/{name}", HttpCompletionOption.ResponseHeadersRead, stop))
            {
                answer.EnsureSuccessStatusCode();
                long total = answer.Content.Headers.ContentLength ?? 0, done = 0;
                await using var from = await answer.Content.ReadAsStreamAsync(stop);
                await using var to = File.Create(part);
                var buffer = new byte[1 << 16];
                for (int n; (n = await from.ReadAsync(buffer, stop)) > 0;)
                {
                    await to.WriteAsync(buffer.AsMemory(0, n), stop);
                    done += n;
                    if (total > 0) progress.Report((double)done / total);
                }
            }
            string actual;
            await using (var f = File.OpenRead(part)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, stop));
            if (actual != expected) { File.Delete(part); throw new IOException("The downloaded Tor does not match the checksum of the Tor Project, so it was not installed."); }
            File.Move(part, file, true);
            await UnpackAsync(file, version, stop);
        }
    }

    /// <summary>Installs a checked download; the download is removed only once Tor is in place.</summary>
    private async Task UnpackAsync(string file, string version, CancellationToken stop)
    {
        var fresh = _install + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        // The extractor does not make the folder itself.
        Directory.CreateDirectory(fresh);
        await using (var f = File.OpenRead(file))
        await using (var gz = new GZipStream(f, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gz, fresh, overwriteFiles: true, stop);
        if (!File.Exists(Path.Combine(fresh, "tor", Exe))) throw new IOException("The Tor download has no Tor program.");
        Stop();
        if (Directory.Exists(_install)) Directory.Delete(_install, true);
        Directory.Move(fresh, _install);
        // The folder name on the download page is the number of the Tor Browser release; the program tells its own version.
        File.WriteAllText(Path.Combine(_install, "version.txt"), await OwnVersionAsync() ?? "");
        File.WriteAllText(Path.Combine(_install, "release.txt"), version);
        File.Delete(file);
    }

    private ProcessStartInfo Start(params string[] args)
    {
        var place = Path.GetDirectoryName(Program)!;
        var info = new ProcessStartInfo(Program, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = place };
        // Its libraries lie beside it, where only Windows looks by itself.
        if (!OperatingSystem.IsWindows()) info.Environment["LD_LIBRARY_PATH"] = place;
        return info;
    }

    [GeneratedRegex(@"Tor version (\d+(?:\.\d+)+)")] private static partial Regex TorVersion();

    private async Task<string?> OwnVersionAsync()
    {
        var info = Start("--version");
        using var p = Process.Start(info);
        if (p is null) return null;
        var text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        var m = TorVersion().Match(text);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The version of the installed Tor, such as 0.4.8.13, or null.</summary>
    public string? Version
    {
        get
        {
            var f = Path.Combine(_install, "version.txt");
            var v = File.Exists(f) ? File.ReadAllText(f).Trim() : "";
            return Installed && v.Length > 0 ? v : null;
        }
    }

    /// <summary>Starts the Tor of this app and waits until it has joined the Tor network. <paramref name="progress"/> gets its bootstrap, from 0 to 1.</summary>
    public async Task StartAsync(IProgress<double> progress, CancellationToken stop = default)
    {
        if (Own) return;
        Directory.CreateDirectory(_data);
        var info = Start();
        // The control port, only on this computer and with a cookie, lets this app ask which exit is in use.
        if (File.Exists(ControlFile)) File.Delete(ControlFile);
        foreach (var a in new[] { "--SocksPort", $"127.0.0.1:{Port}", "--DataDirectory", _data, "--Log", "notice stdout",
                     "--GeoIPFile", Path.Combine(_install, "data", "geoip"), "--GeoIPv6File", Path.Combine(_install, "data", "geoip6"),
                     "--ControlPort", "127.0.0.1:auto", "--ControlPortWriteToFile", ControlFile, "--CookieAuthentication", "1" })
            info.ArgumentList.Add(a);
        if (Country is { Length: 2 } cc) foreach (var a in new[] { "--ExitNodes", "{" + cc + "}", "--StrictNodes", "1" }) info.ArgumentList.Add(a);
        Started = Country;
        var p = Process.Start(info) ?? throw new IOException("Tor did not start.");
        _process = p;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                var at = line.IndexOf("Bootstrapped ", StringComparison.Ordinal);
                if (at < 0) continue;
                var pct = line[(at + 13)..].Split('%')[0];
                if (int.TryParse(pct, out var n)) { progress.Report(n / 100.0); if (n == 100) ready.TrySetResult(); }
            }
            ready.TrySetException(new IOException("Tor stopped while it was starting."));
        });
        try { await ready.Task.WaitAsync(TimeSpan.FromMinutes(2), stop); }
        catch { Stop(); throw; }
    }

    /// <summary>The two-letter code of the only country to leave the Tor network from, or null for any.</summary>
    public string? Country { get; set; }
    /// <summary>The country that the running Tor was started with.</summary>
    public string? Started { get; private set; }
    private string ControlFile => Path.Combine(_data, "control-port.txt");

    /// <summary>Sends commands to the control port of the Tor of this app and returns the answer of each (without the 250 lines' codes).</summary>
    private async Task<List<string>> ControlAsync(IEnumerable<string> commands, CancellationToken stop)
    {
        if (!Own || !File.Exists(ControlFile)) throw new IOException("Tor of this app does not run.");
        var at = File.ReadAllText(ControlFile).Trim().Split('=').Last();
        int colon = at.LastIndexOf(':');
        using var c = new TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(10000);
        await c.ConnectAsync(at[..colon], int.Parse(at[(colon + 1)..]), limit.Token);
        using var s = c.GetStream();
        using var r = new StreamReader(s, System.Text.Encoding.ASCII);
        var w = new StreamWriter(s, System.Text.Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        var cookie = Convert.ToHexString(await File.ReadAllBytesAsync(Path.Combine(_data, "control_auth_cookie"), limit.Token));
        var answers = new List<string>();
        foreach (var command in commands.Prepend("AUTHENTICATE " + cookie))
        {
            await w.WriteLineAsync(command);
            var text = new System.Text.StringBuilder();
            while (await r.ReadLineAsync(limit.Token) is { } line)
            {
                if (line.Length < 4) continue;
                if (line[0] != '2') throw new IOException("Tor said: " + line);
                if (line[3] == '+') { text.AppendLine(line[4..]); while (await r.ReadLineAsync(limit.Token) is { } d && d != ".") text.AppendLine(d); continue; }
                // The last line, "250 OK", only ends the answer.
                if (line[3] == ' ') break;
                text.AppendLine(line[4..]);
            }
            answers.Add(text.ToString());
        }
        return answers.Skip(1).ToList();
    }

    /// <summary>The two-letter code of the country whose exit carries the connection to <paramref name="target"/> (host:port), or null.</summary>
    public async Task<string?> ExitCountryAsync(int port, CancellationToken stop = default)
    {
        var streams = (await ControlAsync(["GETINFO stream-status"], stop))[0];
        var circuit = streams.Split('\n').Select(l => l.Trim().Split(' ')).FirstOrDefault(f => f.Length >= 4 && f[1] == "SUCCEEDED" && f[3].EndsWith(":" + port))?[2];
        if (circuit is null) return null;
        var circuits = (await ControlAsync(["GETINFO circuit-status"], stop))[0];
        var path = circuits.Split('\n').Select(l => l.Trim().Split(' ')).FirstOrDefault(f => f.Length >= 3 && f[0] == circuit)?[2];
        var last = path?.Split(',').Last().TrimStart('$').Split('~', '=')[0];
        if (last is null) return null;
        var ns = (await ControlAsync([$"GETINFO ns/id/{last}"], stop))[0];
        var r = ns.Split('\n').Select(l => l.Trim().Split(' ')).FirstOrDefault(f => f.Length >= 7 && f[0] == "r");
        if (r is null) return null;
        var geo = (await ControlAsync([$"GETINFO ip-to-country/{r[6]}"], stop))[0];
        var cc = geo.Split('=').Last().Trim();
        return cc.Length == 2 && cc != "??" ? cc : null;
    }

    /// <summary>Asks Tor for new paths, so that new connections leave from another exit.</summary>
    public Task NewExitAsync(CancellationToken stop = default) => ControlAsync(["SIGNAL NEWNYM"], stop);

    /// <summary>The two-letter codes of the countries that have exits in the Tor network now, from the consensus of the running Tor.</summary>
    public async Task<List<string>> ExitCountriesAsync(CancellationToken stop = default)
    {
        var all = (await ControlAsync(["GETINFO ns/all"], stop))[0].Split('\n');
        var ips = new List<string>();
        string? ip = null;
        foreach (var raw in all)
        {
            var f = raw.Trim().Split(' ');
            if (f[0] == "r" && f.Length >= 7) ip = f[6];
            else if (f[0] == "s" && ip is not null) { if (f.Contains("Exit") && !f.Contains("BadExit") && f.Contains("Running")) ips.Add(ip); ip = null; }
        }
        var found = new HashSet<string>();
        foreach (var batch in ips.Distinct().Chunk(200))
        {
            var answer = (await ControlAsync(["GETINFO " + string.Join(' ', batch.Select(i => "ip-to-country/" + i))], stop))[0];
            foreach (var line in answer.Split('\n'))
            {
                var cc = line.Split('=').Last().Trim();
                if (cc.Length == 2 && cc != "??") found.Add(cc);
            }
        }
        return [.. found];
    }

    /// <summary>Whether the running Tor can reach a web site now: a quick test of its exits.</summary>
    public static async Task<bool> WorksAsync(CancellationToken stop = default)
    {
        try
        {
            using var c = new TcpClient();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(45000);
            await c.ConnectAsync("127.0.0.1", Port, limit.Token);
            var s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 }, limit.Token);
            var b = new byte[10];
            await s.ReadExactlyAsync(b.AsMemory(0, 2), limit.Token);
            var name = "check.torproject.org"u8.ToArray();
            await s.WriteAsync((byte[])[5, 1, 0, 3, (byte)name.Length, .. name, 1, 187], limit.Token);
            await s.ReadExactlyAsync(b.AsMemory(0, 4), limit.Token);
            return b[1] == 0;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException) { return false; }
    }

    public void Stop()
    {
        try { if (_process is { HasExited: false } p) { p.Kill(); p.WaitForExit(5000); } } catch (InvalidOperationException) { }
        _process?.Dispose();
        _process = null;
    }

    public void Dispose() => Stop();
}
