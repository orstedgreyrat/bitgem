// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bitgem.Wallet;

/// <summary>What vps.json keeps. No password: after the first connection the app has an SSH key of its own.</summary>
public sealed class VpsData
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    /// <summary>The person signs in with the key that the app made, not with a password. Before a VPS is connected, the first page shows that key.</summary>
    public bool OwnKey { get; set; }
    /// <summary>Keys that were replaced and may still open the VPS, because it could not be told.</summary>
    public List<string> OldKeys { get; set; } = [];
}

/// <summary>Bitgem Miner VPS (docs/VPS.md): connects a VPS and installs the engine there. Everything runs there; the app only shows and controls it.</summary>
/// <param name="folder">Where vps.json and the app's SSH key are.</param>
/// <param name="programs">The folder with bitgem-vps.txt, which says where the engine for Linux is.</param>
public sealed partial class Vps(string folder, string programs, Network net, Node node, MiningService mining, ValidatorService validator) : IDisposable
{
    /// <summary>This program answers SSH's question for the password with what is in this variable, see <see cref="Askpass"/>.</summary>
    private const string Ask = "BITGEM_SSH_ANSWER";
    /// <summary>Only for tests: another program in place of ssh.</summary>
    public string Ssh { get; init; } = "ssh";

    private string DataFile => Path.Combine(folder, "vps.json");
    /// <summary>Where the app's SSH key is: a folder that the person finds easily.</summary>
    public string KeyPath { get; init; } = Path.Combine(folder, "id_ed25519");
    private string KeyFile => KeyPath;
    private string KnownHosts => Path.Combine(folder, "known_hosts");
    /// <summary>The file beside the app that says which engine belongs to it: SHA-256, size and address, a line each. With it the program is Bitgem Miner VPS.</summary>
    public const string PackageFile = "bitgem-vps.txt";
    private (string Hash, long Size, string Url)? _package;
    /// <summary>The hash comes with the app, so a file that was changed on GitHub is refused.</summary>
    private (string Hash, long Size, string Url) Package
    {
        get
        {
            if (_package is { } p) return p;
            string[] lines;
            try { lines = File.ReadAllLines(Path.Combine(programs, PackageFile)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lines = []; }
            if (lines is not [var hash, var size, var url, ..] || !PackageHash().IsMatch(hash) || !long.TryParse(size, out var bytes) || bytes <= 0 || !PackageUrl().IsMatch(url))
                throw new WalletException($"The file {PackageFile} is missing beside this app or damaged. Install the app again.");
            return (_package = (hash, bytes, url)).Value;
        }
    }
    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex PackageHash();
    [GeneratedRegex("^(https|file)://[A-Za-z0-9._/-]+$")] private static partial Regex PackageUrl();
    private EngineLink _link = null!;
    private EngineState? _state;
    private bool _torn, _connecting;

    public VpsData Data { get; private set; } = new();
    /// <summary>A server was connected.</summary>
    public bool Known => Data.Host.Length > 0;
    public string Name => Data.Port == 22 ? Data.Host : $"{Data.Host}:{Data.Port}";
    public bool Connected => _link.Fresh && _state is not null;
    public string? Problem => _link.Problem;
    /// <summary>The engine there is another version than the one that came with this app.</summary>
    public bool Older => Connected && _link.Version != Version;
    /// <summary>The first news after a connection was made.</summary>
    public event Action? Arrived;

    /// <summary>One line about the computer.</summary>
    public string Computer => _state is not { Memory: > 0 } s ? "" : string.Create(CultureInfo.InvariantCulture, $"{s.Cores} core{(s.Cores == 1 ? "" : "s")} · {s.MemoryUsed / 1024.0:0.0} of {s.Memory / 1024.0:0.0} GB memory · on for {(s.UpHours < 48 ? $"{s.UpHours} h" : $"{s.UpHours / 24} days")}");

    private string Version => Package.Hash;
    private string There => ".bitgem-vps" + (net.Practice ? "-practice" : "");

    /// <summary>The password of the engine there, which also checks it there.</summary>
    public IAppLock Lock { get; private set; } = null!;
    /// <summary>The password was changed from another PC: this app has to ask for it again.</summary>
    public event Action? MustUnlock;

    private sealed class FarLock(Vps vps) : IAppLock
    {
        public bool Exists => vps._state?.HasLock == true;
        public Task OpenAsync(string password) => vps._link.UnlockAsync(password);
        public Task AllowAsync(string password) => vps._link.CallAsync("lock.allow", password);
        public Task SetAsync(string old, string password) => vps._link.SetPasswordAsync(old, password);
        public void Forget() { }
    }

    /// <summary>Call before anything else runs: the engine here must not start.</summary>
    public void Load(MinerWallet wallet)
    {
        try { Data = JsonSerializer.Deserialize<VpsData>(File.ReadAllText(DataFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        try { BringKey(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Lock = new FarLock(this);
        _torn = true;
        _link = new EngineLink(() => Known && !_connecting ? Start($"exec {There}/bitgem-miner-cli --attach --data {There}/data", null) : throw new WalletException("No VPS is connected"), Explain)
        {
            News = (state, log, all) =>
            {
                if (state is not null) { _state = state; mining.Show(state, log, all); validator.Show(state); } else mining.ShowLog(log, all);
                if (_torn && state is not null) { _torn = false; Arrived?.Invoke(); }
            },
            Lost = why => { _torn = true; mining.ShowLost(why); validator.ShowLost(why); },
            Refused = () => MustUnlock?.Invoke(),
        };
        mining.GoFar(_link);
        validator.GoFar(_link);
        wallet.Far = (_link, () => _state?.HasWallet == true);
        // The balances and the validator page ask the node there.
        node.Far = async (method, name, stop, args) => await _link.CallAsync("rpc", stop, method, name, args);
        _link.Begin();
    }

    private void Save()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(DataFile + ".new", JsonSerializer.Serialize(Data));
        File.Move(DataFile + ".new", DataFile, true);
    }

    // ---- SSH ----

    /// <summary>A person can sign in with a password, a key file, or a key file that has a password.</summary>
    /// <param name="Keep">The file is a key of the app, not a copy for the moment.</param>
    /// <param name="Known">The identity of the server was seen before.</param>
    private sealed record SignIn(string Password, string? File, bool Keep = false, bool Known = false) : IDisposable
    {
        public void Dispose() { if (File is not null && !Keep) System.IO.File.Delete(File); }
    }

    /// <summary>When ssh asks for the password it starts this program again. True: it was answered, and the program should end.</summary>
    public static bool Askpass()
    {
        if (Environment.GetEnvironmentVariable(Ask) is not { } answer) return false;
        using var o = Console.OpenStandardOutput();
        o.Write(Encoding.UTF8.GetBytes(answer + "\n"));
        return true;
    }

    /// <summary>The documents of the person, but not when OneDrive copies them to the internet: the key is secret.</summary>
    public static string KeyPlace(Network net)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        bool copied = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable).Any(o => o is { Length: > 0 } && documents.StartsWith(o, StringComparison.OrdinalIgnoreCase));
        return Path.Combine(documents.Length == 0 || copied ? home : documents, "Bitgem Miner VPS", "miner-key" + (net.Practice ? "-practice" : net.Chain == "main" ? "" : "-" + net.Chain));
    }

    /// <summary>Before 24 Dec 2026 the key was in the data folder of the app.</summary>
    private void BringKey()
    {
        var old = Path.Combine(folder, "id_ed25519");
        if (old == KeyFile || File.Exists(KeyFile) || !File.Exists(old) || !File.Exists(old + ".pub")) return;
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        File.Copy(old + ".pub", KeyFile + ".pub", true);
        File.Copy(old, KeyFile);
        Close(KeyFile);
        File.Delete(old);
        File.Delete(old + ".pub");
    }

    private Process Start(string command, SignIn? first)
    {
        if (first is null && !File.Exists(KeyFile)) throw new WalletException($"The SSH key is gone. Put it back: {KeyFile}");
        var info = new ProcessStartInfo(Ssh) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        void Add(params string[] a) { foreach (var x in a) info.ArgumentList.Add(x); }
        void Option(string o) => Add("-o", o);
        // Nothing of the person's own SSH settings, and nothing written there.
        Add("-F", "none", "-T", "-p", Data.Port.ToString(CultureInfo.InvariantCulture));
        Option($"UserKnownHostsFile=\"{KnownHosts.Replace('\\', '/')}\"");
        Option("GlobalKnownHostsFile=none");
        Option("ConnectTimeout=15"); Option("ServerAliveInterval=10"); Option("ServerAliveCountMax=3");
        Option("IdentitiesOnly=yes"); Option("IdentityAgent=none"); Option("NumberOfPasswordPrompts=1"); Option("LogLevel=ERROR");
        // The server's identity is remembered at the first connection; another one later is refused.
        Option("StrictHostKeyChecking=" + (first is null or { Known: true } ? "yes" : "accept-new"));
        if (first is null) { Option("BatchMode=yes"); Add("-i", KeyFile); }
        else if (first.File is { } key) { Option("PasswordAuthentication=no"); Option("KbdInteractiveAuthentication=no"); Add("-i", key); }
        else { Option("PubkeyAuthentication=no"); Option("PreferredAuthentications=password,keyboard-interactive"); }
        if (first is not null)
        {
            info.Environment["SSH_ASKPASS"] = Environment.ProcessPath;
            info.Environment["SSH_ASKPASS_REQUIRE"] = "force";
            info.Environment["DISPLAY"] = info.Environment.TryGetValue("DISPLAY", out var d) && d?.Length > 0 ? d : ":0";
            info.Environment[Ask] = first.Password;
        }
        Add("--", $"{Data.User}@{Data.Host}", command);
        try { return Process.Start(info) ?? throw new WalletException("SSH did not start."); }
        catch (System.ComponentModel.Win32Exception) { throw new WalletException(OperatingSystem.IsWindows() ? "Windows has no SSH program. Add it under Settings, System, Optional features: OpenSSH Client." : "This computer has no SSH program. Install the package openssh-client."); }
    }

    /// <summary>Runs a shell script there and gives what it wrote.</summary>
    /// <param name="heard">Is told each line at once.</param>
    private async Task<string> RunAsync(string script, SignIn? first, string? line, CancellationToken stop, Action<string>? heard = null)
    {
        // The script travels in the command, so that its input stays free, and no quote in it can go wrong.
        using var p = Start($"sh -c \"$(echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(script.ReplaceLineEndings("\n")))} | base64 -d)\"", first);
        return await EndAsync(p, async () => { if (line is not null) await p.StandardInput.WriteLineAsync(line); }, stop, heard);
    }

    private async Task<string> EndAsync(Process p, Func<Task> feed, CancellationToken stop, Action<string>? heard)
    {
        using var end = stop.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var output = heard is null ? p.StandardOutput.ReadToEndAsync(CancellationToken.None) : ReadLinesAsync(p, heard);
        var errors = p.StandardError.ReadToEndAsync(CancellationToken.None);
        try { await feed(); p.StandardInput.Close(); } catch (IOException) { } // the reason is in the errors
        await p.WaitForExitAsync(CancellationToken.None);
        stop.ThrowIfCancellationRequested();
        var said = await output;
        if (p.ExitCode == 0) return said;
        // Own scripts say what is wrong on a line that begins with "problem:".
        if (Regex.Match(said, "^problem: (.+)$", RegexOptions.Multiline) is { Success: true } m) throw new WalletException(m.Groups[1].Value.Trim());
        throw new WalletException(Explain(await errors));
    }

    private static async Task<string> ReadLinesAsync(Process p, Action<string> heard)
    {
        var all = new StringBuilder();
        while (await p.StandardOutput.ReadLineAsync() is { } line) { heard(line); all.AppendLine(line); }
        return all.ToString();
    }

    private const string OtherIdentity = "This server has another identity than before. If you installed it again, press Remove and connect it again. If not, somebody may be in between.";
    private string Explain(string errors)
    {
        if (errors.Contains("IDENTIFICATION HAS CHANGED") || errors.Contains("Host key verification failed")) return OtherIdentity;
        if (errors.Contains("Permission denied")) return !Data.OwnKey ? _byFile ? "The VPS did not accept this key file for this user." : "The VPS did not accept this user and password." : Data.User == "root" ? "The VPS did not accept this key. Paste it at your provider first. Some providers use another user than root." : $"The VPS did not accept this key for the user {Data.User}. Paste it at your provider first. Many providers use the user root.";
        if (errors.Contains("Could not resolve") || errors.Contains("not known")) return $"There is no server with the address {Data.Host}.";
        if (errors.Contains("refused")) return $"The server answers, but not for SSH on port {Data.Port}.";
        if (errors.Contains("timed out") || errors.Contains("No route") || errors.Contains("unreachable")) return "The VPS does not answer. Is it on, and is the address right?";
        if (errors.Contains("invalid format") || errors.Contains("error in libcrypto") || errors.Contains("incorrect passphrase")) return "This key file could not be opened. It must be an OpenSSH key; if it has a password, type that too.";
        var last = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last is null ? "The connection to the VPS was lost" : last.Length > 200 ? last[..200] : last;
    }

    // ---- Connect and install ----

    /// <summary>What is wrong with the fields, or null.</summary>
    public static string? AddressProblem(string server, string user) =>
        Split(server) is null ? "Type the address of the server, such as 203.0.113.10." : !UserName().IsMatch(user.Trim()) ? "Type the user of the server, such as root." : null;

    private static (string Host, int Port)? Split(string server)
    {
        var m = Server().Match(server.Trim());
        if (!m.Success) return null;
        int port = m.Groups[2].Success ? int.TryParse(m.Groups[2].Value, out var p) ? p : 0 : 22;
        return port is > 0 and < 65536 ? (m.Groups[1].Value, port) : null;
    }
    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9.-]{0,252})(?::(\d{1,5}))?$")] private static partial Regex Server();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.-]{0,31}$")] private static partial Regex UserName();

    /// <summary>Before a VPS is connected: the key that the first page shows, or null when the person signs in in another way. Providers such as Google Cloud take the user from its end.</summary>
    public string? KeyFor(string user) => !Known && Data.OwnKey && File.Exists(KeyFile) && Body() is { } b ? $"ssh-ed25519 {b} {(UserName().IsMatch(user.Trim()) ? user.Trim() : DefaultUser)}" : null;
    /// <summary>The user of the key that the first page shows.</summary>
    public string KeyUser => Data.User.Length > 0 ? Data.User : DefaultUser;
    private const string DefaultUser = "miner";

    private string? Body(string end = "")
    {
        try { return File.ReadAllText(KeyFile + end + ".pub").Split(' ') is [_, { Length: > 60 } b, ..] ? b.Trim() : null; }
        catch (IOException) { return null; }
    }

    /// <summary>Makes the key for the first page. One that was made before comes back, unless another is asked for.</summary>
    public async Task CreateKeyAsync(string user, bool another)
    {
        if (Known) return;
        Directory.CreateDirectory(folder);
        if (another) await MakeNewKeyAsync(default); else await MakeKeyAsync(default);
        if (another) TakeNewKey();
        KeepUser(user);
    }

    /// <summary>The user is remembered with the key: it may take a while until the server is made.</summary>
    public void KeepUser(string user)
    {
        if (Known) return;
        Data = new() { OwnKey = true, User = UserName().IsMatch(user.Trim()) && user.Trim() != "root" ? user.Trim() : DefaultUser };
        Save();
    }

    /// <summary>Back to a password. The key stays, it may be at the provider already.</summary>
    public void LeaveKey()
    {
        if (Known) return;
        Data = new();
        Save();
    }

    /// <summary>Signs in once, leaves the app's key there, and installs the engine. The work stays where it is.</summary>
    public async Task ConnectAsync(string server, string user, string password, string file, Action<string> tell, CancellationToken stop)
    {
        if (AddressProblem(server, user) is { } wrong) throw new WalletException(wrong);
        file = file.Trim().Trim('"');
        bool own = !Known && Data.OwnKey;
        if (own) (password, file) = ("", "");
        else if (file.Length == 0 && password.Length == 0) throw new WalletException("Type the password of the server, or choose an SSH key file.");
        if (file.Length > 0 && !File.Exists(file)) throw new WalletException("This SSH key file does not exist.");
        _ = Package;
        var before = Data;
        _connecting = true;
        _link.Renew(true);
        (_state, _torn) = (null, true);
        try
        {
            var (host, port) = Split(server)!.Value;
            Data = new() { Host = host, Port = port, User = user.Trim(), OwnKey = own };
            Directory.CreateDirectory(folder);
            File.Delete(KnownHosts);
            tell("Connecting");
            await MakeKeyAsync(stop);
            using var first = own ? new SignIn("", KeyFile, Keep: true) : await SignInAsync(password, file, stop);
            var key = Body() ?? throw new WalletException("The key for the VPS could not be made.");
            await RunAsync($$"""
                fail() { echo "problem: $1"; exit 1; }
                [ "$(uname -s)" = Linux ] && [ "$(uname -m)" = x86_64 ] || fail "The server needs Linux on a 64-bit Intel or AMD processor, and this one has $(uname -s) on $(uname -m)."
                [ -d /run/systemd/system ] || fail "This server does not use systemd, which keeps the engine running."
                [ "$(id -u)" = 0 ] || sudo -n true 2>/dev/null || { read -r p; printf '%s\n' "$p" | sudo -S -p '' true 2>/dev/null; } || fail "This user may not install programs. Use root, or a user with sudo."
                m=$(awk '/^MemTotal/{print int($2/1024)}' /proc/meminfo)
                [ "$m" -ge 2900 ] || fail "Mining needs a server with at least 3 GB of memory, and this one has $m MB."
                d=$(df -Pm "$HOME" | awk 'NR==2{print $4}')
                [ "$d" -ge 3000 ] || fail "The engine and the blocks need 3 GB of free disk space, and this server has $d MB."
                command -v curl >/dev/null || command -v wget >/dev/null || fail "This server has no program to download with. Install curl there: apt install curl"
                {{AddKey(key)}}
                """, first, password, stop);
            await InstallAsync(tell, stop);
            tell("Starting the engine");
            await RunAsync($$"""
                fail() { echo "problem: $1"; exit 1; }
                f=/etc/systemd/system/{{Unit}}.service
                cat > "$HOME/{{There}}/service" <<END
                [Unit]
                Description=Bitgem Miner, controlled from a PC
                After=network-online.target
                Wants=network-online.target
                ConditionPathExists=$HOME/{{There}}/bitgem-miner-cli
                [Service]
                User=$(id -un)
                Environment=HOME=$HOME
                WorkingDirectory=$HOME/{{There}}
                ExecStart=$HOME/{{There}}/bitgem-miner-cli --serve --network {{(net.Practice ? "practice" : net.Chain)}} --data $HOME/{{There}}/data
                KillMode=mixed
                Restart=always
                RestartSec=3
                RestartPreventExitStatus=200 203
                TimeoutStopSec=120
                [Install]
                WantedBy=multi-user.target
                END
                if [ "$(id -u)" = 0 ]; then asroot() { "$@"; }; elif sudo -n true 2>/dev/null; then asroot() { sudo -n "$@"; }; else read -r p; asroot() { printf '%s\n' "$p" | sudo -S -p '' "$@"; }; fi
                asroot cp "$HOME/{{There}}/service" "$f" && asroot chmod 644 "$f" && asroot systemctl daemon-reload && asroot systemctl enable {{Unit}} >/dev/null 2>&1 && asroot systemctl restart {{Unit}} || fail "The service of the engine could not be started."
                """, first, password, stop);
            Save();
        }
        catch { Data = before; throw; }
        finally { _connecting = false; _link.Renew(true); }
        await WaitForLinkAsync(stop);
    }

    /// <summary>The same VPS at another address, such as after the provider gave it a new one. Nothing is installed again; a server with another identity is refused.</summary>
    public async Task ChangeAddressAsync(string server, Action<string> tell, CancellationToken stop)
    {
        if (!Known) throw new WalletException("No VPS is connected");
        if (AddressProblem(server, Data.User) is { } wrong) throw new WalletException(wrong);
        var (host, port) = Split(server)!.Value;
        var (before, seen) = (Data, File.Exists(KnownHosts) ? await File.ReadAllTextAsync(KnownHosts, stop) : "");
        // The identity that was seen at the first connection is written down for the new address, so SSH asks for the same one there.
        var name = port == 22 ? host.ToLowerInvariant() : $"[{host.ToLowerInvariant()}]:{port}";
        _connecting = true;
        try
        {
            tell("Looking for your VPS");
            _link.Renew(false);
            Data = new() { Host = host, Port = port, User = before.User, OwnKey = before.OwnKey, OldKeys = before.OldKeys };
            await File.WriteAllLinesAsync(KnownHosts, seen.Split('\n').Select(l => l.Trim().Split(' ', 2)).Where(p => p.Length == 2 && !p[0].StartsWith('#')).Select(p => $"{name} {p[1]}").Distinct(), stop);
            await RunAsync($$"""
                [ -x "$HOME/{{There}}/bitgem-miner-cli" ] || { echo "problem: The engine of Bitgem Miner is not on this server."; exit 1; }
                """, null, null, stop);
            Save();
        }
        catch (Exception e)
        {
            Data = before;
            File.WriteAllText(KnownHosts, seen);
            if (e is WalletException && e.Message == OtherIdentity) throw new WalletException("Another server answers at this address, not your VPS.");
            throw;
        }
        finally { _connecting = false; _link.Renew(false); }
        tell("Connecting");
        await WaitForLinkAsync(stop);
    }

    private bool _byFile;

    /// <summary>What the person signs in with. A key file is copied for the moment: SSH refuses one that others can read, and where the person keeps it is not for this app to change.</summary>
    private async Task<SignIn> SignInAsync(string password, string file, CancellationToken stop)
    {
        Directory.CreateDirectory(folder);
        _byFile = file.Length > 0;
        if (!_byFile) return new(password, null);
        // The public half, a PuTTY key or something else: SSH would only say that the server refused.
        var head = new byte[100];
        using (var f = File.OpenRead(file)) head = head[..await f.ReadAtLeastAsync(head, head.Length, false, stop)];
        if (Encoding.ASCII.GetString(head) is var text && !(text.Contains("-----BEGIN ") && text.Contains("PRIVATE KEY-----")))
            throw new WalletException(file.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? "This is the public half of the key. Choose the file with the same name without .pub." : "This is not an OpenSSH private key. Choose the file that belongs to the public key at your provider.");
        var own = Path.Combine(folder, "first-key");
        File.WriteAllText(own, "");
        Close(own);
        File.WriteAllBytes(own, await File.ReadAllBytesAsync(file, stop));
        return new(password, own);
    }

    /// <summary>For somebody who forgot the password of the app: who can sign in to the server may choose a new one. Nothing else changes there.</summary>
    public async Task ForgetLockAsync(string password, string file, CancellationToken stop)
    {
        file = file.Trim().Trim('"');
        if (file.Length == 0 && password.Length == 0) throw new WalletException("Type the password of the server, or choose an SSH key file.");
        if (file.Length > 0 && !File.Exists(file)) throw new WalletException("This SSH key file does not exist.");
        using var first = await SignInAsync(password, file, stop);
        await RunAsync($"""rm -f "$HOME/{There}/data/miner-lock.json" """, first, null, stop);
        _link.Renew(true);
        (_state, _torn) = (null, true);
        await WaitForLinkAsync(stop);
    }

    private string Unit => "bitgem-vps" + (net.Practice ? "-practice" : "");

    /// <summary>When the engine there is another version than the one that belongs to this app, the VPS downloads that and puts it in place. The old one runs on until it is started again.</summary>
    private async Task InstallAsync(Action<string> tell, CancellationToken stop)
    {
        var there = (await RunAsync($"""mkdir -p "$HOME/{There}/data"; chmod 700 "$HOME/{There}" "$HOME/{There}/data"; cat "$HOME/{There}/version" 2>/dev/null || true""", null, null, stop)).Trim();
        if (there == Version) return;
        tell("Downloading the engine");
        await RunAsync($$"""
            cd "$HOME/{{There}}" || exit 1
            rm -f new.*; f=$(mktemp new.XXXXXX) || exit 1
            if command -v curl >/dev/null; then curl -fsSL --connect-timeout 20 --retry 2 -o "$f" '{{Package.Url}}' & else wget -q -T 20 -t 3 -O "$f" '{{Package.Url}}' & fi
            p=$!; while kill -0 $p 2>/dev/null; do echo "got $(stat -c %s "$f")"; sleep 1; done
            wait $p || { rm -f "$f"; echo "problem: The VPS could not download the engine from GitHub. Try again in a moment."; exit 1; }
            mv -f "$f" new.tar.gz
            """, null, null, stop, line =>
        {
            if (line.StartsWith("got ") && long.TryParse(line.AsSpan(4), out var got) && got > 0) tell($"Downloading the engine · {Math.Min(100, 100 * got / Package.Size)}%");
        });
        tell("Installing");
        await RunAsync($$"""
            fail() { echo "problem: $1"; exit 1; }
            cd "$HOME/{{There}}" || exit 1
            [ "$(sha256sum new.tar.gz | cut -d' ' -f1)" = {{Version}} ] || { rm -f new.tar.gz; fail "The engine that was downloaded is not the one that belongs to this app. Nothing was installed. Try again."; }
            rm -rf next && mkdir next && tar -xzf new.tar.gz -C next && rm new.tar.gz || fail "The engine could not be unpacked."
            next/bitgem-miner-cli --help >/dev/null 2>&1 && next/node/bitgemd -datadir=next --version >/dev/null 2>&1 || fail "The engine does not run on this server. It needs a newer Linux, such as Ubuntu 24.04 or Debian 13."
            mkdir -p node && mv -f next/node/* node/ && mv -f next/bitgem-miner-cli . && rm -rf next && echo {{Version}} > version
            """, null, null, stop);
    }

    /// <summary>Another key for the VPS: it is put there and tried before the old one goes, so nobody is locked out. The work there goes on.</summary>
    public async Task ChangeKeyAsync(Action<string> tell, CancellationToken stop)
    {
        if (!Connected) throw new WalletException("The VPS does not answer. Try again when it does.");
        var old = Body() ?? throw new WalletException("The key of this app cannot be read. Remove the VPS and connect it again.");
        tell("Making a new key");
        await MakeNewKeyAsync(stop);
        var key = Body(".new")!;
        try
        {
            await RunAsync(AddKey(key), null, null, stop);
            tell("Trying the new key");
            using var next = new SignIn("", KeyFile + ".new", Keep: true, Known: true);
            await RunAsync("true", next, null, stop);
        }
        catch (Exception e) when (e is WalletException or OperationCanceledException)
        {
            try { await RunAsync(DropKeys([key]), null, null, CancellationToken.None); } catch (WalletException) { }
            foreach (var f in new[] { KeyFile + ".new", KeyFile + ".new.pub" }) File.Delete(f);
            if (e is OperationCanceledException) throw;
            throw new WalletException("The VPS did not take the new key, so the old one stays." + (e.Message.Contains("did not accept") ? "" : " " + e.Message));
        }
        // From here on it cannot be called back.
        Data.OldKeys.Add(old);
        Save();
        TakeNewKey();
        tell("Removing the old key");
        try { await RunAsync(DropKeys(Data.OldKeys), null, null, CancellationToken.None); }
        catch (WalletException) { throw new WalletException("The new key is in use, but the old one is still on the VPS. Press Change key again later."); }
        Data.OldKeys.Clear();
        Save();
    }

    private static string AddKey(string key) => $$"""
        umask 077; mkdir -p "$HOME/.ssh"; k="$HOME/.ssh/authorized_keys"; touch "$k"
        grep -qF '{{key}}' "$k" || { [ -z "$(tail -c1 "$k")" ] || echo >> "$k"; echo 'ssh-ed25519 {{key}} bitgem-miner' >> "$k"; } || exit 1
        """;

    /// <summary>Takes keys out of authorized_keys. Google Cloud writes a line of its own above each key; left alone it would claim the key that comes next.</summary>
    private static string DropKeys(IEnumerable<string> keys) => $$"""
        umask 077; k="$HOME/.ssh/authorized_keys"
        awk -v keys='{{string.Join(' ', keys)}}' '
            BEGIN { n = split(keys, a, " ") }
            { for (i = 1; i <= n; i++) if (index($0, a[i])) { held = ""; next } }
            held != "" { print held; held = "" }
            /^# Added by Google/ { held = $0; next }
            { print }
            END { if (held != "") print held }' "$k" > "$k.new" && cat "$k.new" > "$k" && rm -f "$k.new" || exit 1
        """;

    private async Task MakeNewKeyAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        foreach (var f in new[] { KeyFile + ".new", KeyFile + ".new.pub" }) File.Delete(f);
        await GenerateAsync(KeyFile + ".new", stop);
    }

    private void TakeNewKey()
    {
        File.Move(KeyFile + ".new", KeyFile, true);
        File.Move(KeyFile + ".new.pub", KeyFile + ".pub", true);
    }

    /// <summary>The key that this app uses for the VPS, made once, only for this.</summary>
    private async Task MakeKeyAsync(CancellationToken stop)
    {
        if (File.Exists(KeyFile) && File.Exists(KeyFile + ".pub")) return;
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        File.Delete(KeyFile);
        await GenerateAsync(KeyFile, stop);
    }

    private static async Task GenerateAsync(string file, CancellationToken stop)
    {
        var info = new ProcessStartInfo("ssh-keygen") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-q", "-t", "ed25519", "-N", "", "-C", "bitgem-miner", "-f", file }) info.ArgumentList.Add(a);
        try { using var p = Process.Start(info)!; await p.WaitForExitAsync(stop); }
        catch (System.ComponentModel.Win32Exception) { throw new WalletException(OperatingSystem.IsWindows() ? "Windows has no SSH program. Add it under Settings, System, Optional features: OpenSSH Client." : "This computer has no SSH program. Install the package openssh-client."); }
        if (!File.Exists(file + ".pub")) throw new WalletException("The key for the VPS could not be made.");
        Close(file);
    }

    /// <summary>Only this user may read the file.</summary>
    private static void Close(string file)
    {
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); return; }
        var rules = new FileSecurity();
        rules.SetAccessRuleProtection(true, false);
        rules.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(file).SetAccessControl(rules);
    }

    private async Task WaitForLinkAsync(CancellationToken stop)
    {
        for (var t = Stopwatch.StartNew(); !Connected; await Task.Delay(200, stop))
            if (t.Elapsed.TotalSeconds > 60) throw new WalletException(Problem ?? "The VPS does not answer.");
    }

    /// <summary>Puts the engine of this app on the VPS; it stops for a moment and goes on by itself.</summary>
    public async Task UpdateAsync(Action<string> tell, CancellationToken stop)
    {
        await InstallAsync(tell, stop);
        tell("Starting the engine");
        try { await _link.CallAsync("quit"); } catch (HttpRequestException) { }
        (_state, _torn) = (null, true);
        await Task.Delay(1500, stop);
        await WaitForLinkAsync(stop);
    }

    /// <summary>Removes the engine there with its wallet and its keys, and forgets the server.</summary>
    public async Task RemoveAsync(Action<string> tell)
    {
        if (!Connected) throw new WalletException("The VPS does not answer. Try again when it does.");
        tell("Stopping the VPS");
        await _link.CallAsync("stop");
        tell("Removing");
        // The service file stays, without a program it does nothing; the app's key goes last.
        var keys = Data.OldKeys.Append(Body() ?? "ssh-key-unknown");
        await RunAsync($$"""
            d="$HOME/{{There}}"
            rm -f "$d/bitgem-miner-cli"
            for p in $(pgrep -u "$(id -u)" -f "$d/bitgem-miner-cli --serve"); do kill -TERM $p; done
            i=0; while pgrep -u "$(id -u)" -f "$d/bitgem-miner-cli --serve|$d/node/bitgemd" >/dev/null && [ $i -lt 60 ]; do sleep 1; i=$((i+1)); done
            u=/etc/systemd/system/{{Unit}}.service
            if [ "$(id -u)" = 0 ]; then s=; elif sudo -n true 2>/dev/null; then s="sudo -n"; else s=false; fi
            $s systemctl disable --now {{Unit}} >/dev/null 2>&1 && $s rm -f "$u" && $s systemctl daemon-reload
            rm -rf "$d"
            grep -v ' bitgem-miner$' "$HOME/.ssh/authorized_keys" > "$HOME/.ssh/authorized_keys.new"; cat "$HOME/.ssh/authorized_keys.new" > "$HOME/.ssh/authorized_keys"; rm -f "$HOME/.ssh/authorized_keys.new"
            {{DropKeys(keys)}}
            """, null, null, CancellationToken.None);
        Forget();
    }

    /// <summary>Forgets the server without asking it. What runs there goes on.</summary>
    public void Forget()
    {
        Data = new();
        foreach (var f in new[] { DataFile, KeyFile, KeyFile + ".pub", KnownHosts }) if (File.Exists(f)) File.Delete(f);
        (_state, _torn) = (null, true);
        _link.Renew(true);
        mining.ShowNothing();
        validator.Empty();
    }

    public Task CloseAsync() => _link.CloseAsync();
    public void Dispose() => _link.Dispose();
}
