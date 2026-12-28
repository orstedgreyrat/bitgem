// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace Bitgem.Wallet.App;

public sealed class Settings
{
    public string Theme { get; set; } = "system";
    /// <summary>Minutes without use. 0: only when Windows locks.</summary>
    public double LockAfter { get; set; } = 5;
    public bool AskBeforeSending { get; set; } = true;
    public bool HideBalances { get; set; }
    public bool Tor { get; set; }
    /// <summary>The wallets of the practice network were copied to the test network.</summary>
    public bool PracticeCopied { get; set; }
    /// <summary>The wallets of the test network were copied to the main network, or are not wanted there.</summary>
    public bool TestCopied { get; set; }
    /// <summary>How many times its value rewriting a received payment must cost, 1 to 100: see <see cref="Finality"/>.</summary>
    public int FinalTimes { get; set; } = Finality.Default;
    /// <summary>Servers that the person chose, by network.</summary>
    public Dictionary<string, string> Servers { get; set; } = [];
}

/// <summary>Everything behind the windows: the node, the settings, and the wallets while the app is unlocked.</summary>
public sealed class Session(string folder)
{
    public static Network Net { get; set; } = Network.Default;

    private readonly string _folder = Path.Combine(folder, Net.Practice ? "practice" : Net.Chain);
    /// <summary>The app's files of this network, where Bitgem Miner leaves its requests.</summary>
    public string Folder => _folder;
    private string SettingsFile => Path.Combine(folder, "settings.json");
    private string VaultFile => Path.Combine(_folder, "wallets.dat");
    private CancellationTokenSource _stop = new();
    private Task _starting = Task.CompletedTask;
    private DateTime _waitingSince;
    /// <summary>Every service has its own pauses, so that a slow one does not hold up the others.</summary>
    private sealed class Line(IAccountService service, int pause) { public readonly IAccountService Service = service; public readonly int Pause = pause; public OpenWallet? Of; public DateTime At; public bool Busy; }
    private Line[] _lines = [];

    public Settings Settings { get; private set; } = new();
    public Node Node { get; private set; } = null!;
    public bool NodeReady { get; private set; }
    public string? NodeProblem { get; private set; }
    public Vault? Vault { get; private set; }
    public WalletService? Service { get; private set; }
    public ContractService? Contracts { get; private set; }
    public EvmService? Evm { get; private set; }
    public BitcoinService? Btc { get; private set; }
    private Prices? _prices;
    public OpenWallet? Current { get; private set; }
    /// <summary>The service for a network that is not Bitgem or Bitcoin.</summary>
    public IAccountService? For(CoinNetwork n) => _lines.FirstOrDefault(l => l.Service.Networks.Contains(n))?.Service;
    /// <summary>The Bitgem account that pays on Send. Until the person chooses one, the one that can send most, but never the vault.</summary>
    public Account? FromAccount => Current?.Accounts is not { Count: > 0 } all ? null : all.FirstOrDefault(a => a.Address == _from) ?? all.Where(a => !a.Vault).MaxBy(a => a.Available);
    /// <summary>The Bitgem account that Receive shows. Until the person chooses one, the first.</summary>
    public Account? OnAccount => Current?.Accounts is not { Count: > 0 } all ? null : all.FirstOrDefault(a => a.Address == _on) ?? all[0];
    /// <summary>Send may take the coins of every account.</summary>
    public bool AllAccounts { get; private set; }
    private string? _from, _on, _stake;
    /// <summary>The account that locks GEM on Stake. Until the person chooses one, the one with the most; null: all together.</summary>
    public Account? StakeAccount => StakeAll || Current?.Accounts is not { Count: > 0 } all ? null : all.FirstOrDefault(a => a.Address == _stake) ?? all.Where(a => !a.Vault).MaxBy(a => a.Available);
    public bool StakeAll { get; private set; }
    public void StakeFrom(string? address) => (_stake, StakeAll) = (address, address is null);
    /// <summary>Null: all accounts together.</summary>
    public void PayFrom(string? address) => (_from, AllAccounts) = (address, address is null);
    public void ReceiveOn(string address) => _on = address;
    public string? OpenAccount { get; set; }
    /// <summary>The coin that Send, Receive and the coin page are about.</summary>
    public string CoinId { get; set; } = Asset.Gem.Id;
    public Asset Coin => EvmService.AssetsOf(Current!.Info) is var all ? all.FirstOrDefault(a => a.Id == CoinId) ?? all[0] : null!;
    public bool HasVault => File.Exists(VaultFile) || TestVault is not null;
    /// <summary>The wallets that this person used on the test network, while the main network has none. They hold the real coins of
    /// the other networks too, so they come along: the same password opens them.</summary>
    private string? TestVault => Net.Chain == "main" && !Settings.TestCopied && !File.Exists(VaultFile) && Path.Combine(folder, Network.Test.Chain, "wallets.dat") is var f && File.Exists(f) ? f : null;
    public event Action? Changed;

    public void Load()
    {
        try { Settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        Node = new Node(Path.Combine(AppContext.BaseDirectory, "node", "bitgemd.exe"), Path.Combine(_folder, "node"), Net);
        StartNode();
    }

    public void SaveSettings()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(Settings));
    }

    private void StartNode() => _starting = StartNodeAsync();

    private async Task StartNodeAsync()
    {
        (NodeReady, NodeProblem) = (false, null);
        try
        {
            await Task.Run(() => Node.StartAsync(Settings.Tor));
            NodeReady = true;
        }
        catch (Exception e) when (e is WalletException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { NodeProblem = e.Message; }
        Changed?.Invoke();
        await RefreshAsync();
    }

    public async Task SetTorAsync(bool on)
    {
        if (on)
        {
            using var c = new TcpClient();
            try { await c.ConnectAsync("127.0.0.1", 9050).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception e) when (e is SocketException or TimeoutException) { throw new WalletException("Tor is not running on this computer. Start the Tor service (port 9050) first."); }
        }
        Settings.Tor = on;
        SaveSettings();
        if (Evm is not null) Connect(Vault!); // at once, so that nothing more goes out the old way
        await _starting;
        NodeReady = false;
        Changed?.Invoke();
        await Node.StopAsync();
        if (Service is not null) UseVault(Vault!); // the node has forgotten which wallets were open
        StartNode();
        await _starting;
    }

    public async Task CreateVaultAsync(string password) => UseVault(await Task.Run(() => Vault.Create(VaultFile, password)));
    public async Task UnlockAsync(string password) => UseVault(await Task.Run(() =>
    {
        if (TestVault is { } test)
        {
            var main = Vault.Bring(VaultFile, test, password);
            Settings.TestCopied = true;
            SaveSettings();
            return main;
        }
        var v = Vault.Open(VaultFile, password);
        // The first versions started on the practice network, so wallets with real coins of other networks can be in its file.
        var old = Path.Combine(folder, "practice", "wallets.dat");
        if (Net.Chain != "test" || Settings.PracticeCopied || !File.Exists(old)) return v;
        try { if (v.CopyFrom(old, password)) { Settings.PracticeCopied = true; SaveSettings(); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return v;
    }));

    /// <summary>For a forgotten password. The old file is kept, in case the password comes back.</summary>
    public void SetVaultAside()
    {
        // The wallets of the test network stay in their own file. The person starts new ones here.
        if (TestVault is not null) { Settings.TestCopied = true; SaveSettings(); return; }
        File.Move(VaultFile, VaultFile + $".old-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (Settings.PracticeCopied) { Settings.PracticeCopied = false; SaveSettings(); }
    }

    private void Connect(Vault v)
    {
        string? Own(string id) => Settings.Servers.GetValueOrDefault(id);
        Evm = new(v, n => Own(n.Id), EvmService.Http(Proxy));
        Btc = new(v, () => Own(BtcNetwork.Id), EvmService.Http(Proxy, 30_000_000));
        _prices = new(EvmService.Http(Proxy));
        _lines = [new(Evm, 15), new(new SolanaService(v, () => Own(SolanaService.Net.Id), EvmService.Http(Proxy)), 20), new(new TronService(v, () => Own(TronService.Net.Id), EvmService.Http(Proxy)), 15)];
    }
    private string? Proxy => Settings.Tor ? "socks5://127.0.0.1:9050" : null;

    private void UseVault(Vault v)
    {
        var open = Current?.Info.Id;
        _stop.Cancel();
        _stop = new();
        Vault = v;
        Service = new WalletService(v, Node, Net);
        Contracts = new ContractService(Node, v, Net);
        Connect(v);
        foreach (var w in v.Wallets) Btc!.Open(Service.Open(w));
        Current = Service.Wallets.FirstOrDefault(w => w.Info.Id == open) ?? Service.Wallets.FirstOrDefault();
        Changed?.Invoke();
    }

    public void Lock()
    {
        _stop.Cancel();
        Vault?.Dispose();
        (Vault, Service, Evm, Btc, Current, _prices) = (null, null, null, null, null, null);
        _lines = [];
        CoinId = Asset.Gem.Id;
        (_from, _on, _stake, AllAccounts, StakeAll) = (null, null, null, false, false);
    }

    public void Select(OpenWallet w) { if (w != Current) (_from, _on, _stake, AllAccounts, StakeAll) = (null, null, null, false, false); Current = w; Changed?.Invoke(); _ = RefreshCoinsAsync(); }

    private void Start(OpenWallet w) { Btc!.Open(w); Select(w); }

    public void AddWallet(string name, string color, byte[] entropy, bool restored) => Start(Service!.Open(Vault!.Add(name, color, entropy, restored)));

    public void ImportKey(string name, string color, byte[] key, string net) => Start(net switch { AddressKind.Gem => Service!.Import(name, color, key), AddressKind.Bitcoin => Service!.ImportBtc(name, color, key), _ => Service!.ImportAccount(name, color, key, net) });

    /// <summary>Balances on the other networks, of the open wallet only: a server should not learn which addresses belong together.</summary>
    public Task RefreshCoinsAsync(bool now = false) => Task.WhenAll([RefreshPricesAsync(), RefreshBitcoinAsync(), .. _lines.Select(l => RefreshLineAsync(l, now))]);

    /// <summary>True while the person's Refresh (button or F5) runs.</summary>
    public bool Refreshing { get; private set; }

    /// <summary>Asks every server and the node now, without the usual pauses: the Refresh button and F5.</summary>
    public async Task RefreshAllAsync()
    {
        if (Refreshing || Current is null) return;
        Refreshing = true;
        Changed?.Invoke();
        try { await Task.WhenAll([RefreshAsync(), RefreshPricesAsync(), RefreshBitcoinAsync(true), .. _lines.Select(l => RefreshLineAsync(l, true))]); }
        finally { Refreshing = false; Changed?.Invoke(); }
    }

    private async Task RefreshPricesAsync()
    {
        try { if (_prices is { } p && await p.RefreshAsync(_stop.Token) && p == _prices) Changed?.Invoke(); }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshLineAsync(Line l, bool now)
    {
        if (Current is not { } w || l.Busy || !l.Service.Networks.Any(w.Info.Has)) return;
        var pause = TimeSpan.FromSeconds(w.Info.Evm.Any(e => e.State == EvmState.Waiting && l.Service.Networks.Any(n => n.Id == e.Net)) ? 4 : l.Pause);
        if (!now && w == l.Of && DateTime.UtcNow - l.At < pause) return;
        (l.Busy, l.Of, l.At) = (true, w, DateTime.UtcNow);
        try { await l.Service.RefreshAsync(w, _stop.Token); }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException) { return; }
        finally { l.Busy = false; }
        if (_lines.Contains(l)) Changed?.Invoke();
    }

    /// <summary>On its own, because the first search takes longer. The service itself keeps the pauses that its server needs.</summary>
    public async Task RefreshBitcoinAsync(bool now = false)
    {
        if (Btc is not { } btc || Current is not { } w || !w.Info.HasBtc || w.BtcAgain == DateTime.MaxValue) return;
        if (now) w.BtcAgain = default;
        if (DateTime.UtcNow < w.BtcAgain) return;
        try { await btc.RefreshAsync(w, _stop.Token); }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException) { return; }
        if (btc == Btc) Changed?.Invoke();
    }

    public async Task RefreshAsync()
    {
        if (!NodeReady || Service is not { } s) return;
        try
        {
            await s.RefreshAsync(_stop.Token);
            if (Net.Practice) await ConfirmPracticeAsync(s);
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or RpcException or UnauthorizedAccessException) { return; }
        if (s == Service) Changed?.Invoke();
    }

    /// <summary>Nobody else mines on the practice network, so a payment gets its block after a few seconds.</summary>
    private async Task ConfirmPracticeAsync(WalletService s)
    {
        var waiting = s.Wallets.Any(w => w.Activity.Any(a => a is { Confirmations: 0, Failed: false }));
        if (!waiting) { _waitingSince = default; return; }
        if (_waitingSince == default) _waitingSince = DateTime.UtcNow;
        else if (DateTime.UtcNow - _waitingSince > TimeSpan.FromSeconds(8))
        {
            _waitingSince = default;
            await s.ConfirmWaitingAsync();
            await s.RefreshAsync(_stop.Token);
        }
    }

    public async Task CloseAsync()
    {
        Lock();
        await _starting;
        if (NodeReady) await Node.StopAsync();
        NodeReady = false;
    }

    public string StatusTitle => NodeProblem is not null ? "Not connected" : !NodeReady || Service?.Status is null ? "Starting..." : Current?.Searching == true && Current.Info.Restored ? "Looking for your coins..." :
        Service.Status.Syncing ? $"Catching up {Service.Status.Progress:P0}" : Net.Practice ? "Practice network" : "Up to date";
    public string StatusDetail => NodeProblem ?? (Service?.Status is not { } s || !NodeReady ? "The Bitgem node is loading" : Net.Practice ? $"Block {s.Blocks:N0} · GEM without value{Networks}" : $"Block {s.Blocks:N0} · {s.Peers} connections{(Settings.Tor ? " · Tor" : "")}{Networks}");
    private string Networks => Current is not { } w || w.Info is { SingleKey: true, HasGem: true } ? "" : $"\n{w.Online.Count + 1} of {1 + (w.Info.HasBtc ? 1 : 0) + AllNetworks.All.Count(w.Info.Has)} networks connected";
    /// <summary>The balance of a coin, short enough for lists.</summary>
    public string Balance(OpenWallet w, Asset a) => a.IsGem ? Show(w.Total) : Settings.HideBalances ? "••••••" : w.Coins.TryGetValue(a.Id, out var v) ? $"{Units.Short(v, a.Decimals)} {a.Symbol}" : "-";
    /// <summary>The balance that stands for the whole wallet: GEM, or for a key of another network its first coin.</summary>
    public string Balance(OpenWallet w) => Balance(w, EvmService.AssetsOf(w.Info)[0]);
    /// <summary>What an amount of a coin is worth in dollars now, or empty.</summary>
    public string WorthOf(Asset a, System.Numerics.BigInteger value) => Settings.HideBalances ? "" : _prices?.Text(a, value) ?? "";
    /// <summary>The worth of a balance in dollars, or empty.</summary>
    public string Worth(OpenWallet w, Asset a) => Settings.HideBalances || !w.Coins.TryGetValue(a.Id, out var v) ? "" : _prices?.Text(a, v) ?? "";
    public string Bitcoin(long v) => Settings.HideBalances ? "••••••" : $"{Units.Short(v, 8)} BTC";
    public string Show(long v) => Settings.HideBalances ? "••••••" : Amount.Short(v) + " GEM";
}
