// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Bitgem.Wallet;
using Microsoft.Win32;

namespace Bitgem.Miner;

public partial class App : Application
{
    /// <summary>Changes to <see cref="Network.Main"/> on launch day, together with the wallet.</summary>
    public static Network Net { get; private set; } = Network.Local;

    private Mutex? _single;
    private static string _walletFolder = "";
    public static MiningService Mining { get; private set; } = null!;
    public static ValidatorService Validator { get; private set; } = null!;
    /// <summary>The wallets of this computer, the same as in Bitgem Wallet.</summary>
    public static MinerWallet Wallet { get; private set; } = null!;
    public static string WalletFolder => Path.Combine(_walletFolder, Net.Practice ? "practice" : Net.Chain);
    /// <summary>This is Bitgem Miner VPS: everything runs on a VPS, and the app only shows and controls it. It comes with the engine for the VPS, the other one with the node for this computer.</summary>
    public static bool Far { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "node", Vps.PackageFile));
    public static string Title => Far ? "Bitgem Miner VPS" : "Bitgem Miner";
    /// <summary>Only in Bitgem Miner VPS.</summary>
    public static Vps Vps { get; private set; } = null!;
    public static IAppLock Lock { get; private set; } = null!;
    /// <summary>Minutes without use after which the app locks, chosen in Bitgem Wallet; 0: only with Windows.</summary>
    public static double LockAfter => WalletSetting("LockAfter") is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 5;
    /// <summary>The Tor that this app downloads and runs, when no other Tor runs on the computer.</summary>
    public static TorService Tor { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // SSH asks this program for the password of a VPS, see Core/Vps.cs.
        if (Bitgem.Wallet.Vps.Askpass()) { Shutdown(); return; }
        base.OnStartup(e);
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        // The files of the node belong to Bitgem Wallet, so that both apps have the same blocks. The wallets are only opened for a question of the Validator page (Core/WalletPopup.cs).
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Net = Network.FromArgs(e.Args);
        var at = Array.IndexOf(e.Args, "--data");
        var test = at >= 0 && at + 1 < e.Args.Length ? Path.GetFullPath(e.Args[at + 1]) : null;
        // Only for tests: an easier practice block.
        var easy = Array.IndexOf(e.Args, "--practice-work");
        var work = test is not null && easy >= 0 && int.TryParse(e.Args.ElementAtOrDefault(easy + 1), out var n) && n > 0 ? n : MiningService.PracticeWork;
        _walletFolder = test ?? Path.Combine(local, "Bitgem Wallet");
        var own = test ?? Path.Combine(local, Title);
        Tor = new TorService(own);
        Lock = new AppLock(Path.Combine(own, "miner-lock.json"));
        Exit += (_, _) => Tor.Dispose();
        _single = new Mutex(true, "BitgemMiner-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(own.ToLowerInvariant())))[..16], out var first);
        if (!first)
        {
            MessageBox.Show($"{Title} is already open.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            MessageBox.Show(x.Exception.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            if (MainWindow is not { IsLoaded: true }) Shutdown(1);
        };
        var programs = Path.Combine(AppContext.BaseDirectory, "node");
        // The signatures of the validator, next to the node: the app is the only file that a person sees.
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Mldsa).Assembly, (name, _, _) => name == "bitgem-keys" ? System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(programs, "bitgem-keys.dll")) : 0);
        var node = new Node(Path.Combine(programs, "bitgemd.exe"), Path.Combine(_walletFolder, Net.Practice ? "practice" : Net.Chain, "node"), Net);
        Wallet = new MinerWallet(WalletFolder, node, Net);
        Mining = new MiningService(node, Net, Path.Combine(programs, "bitgem-miner.exe"), Path.Combine(own, "miner.json"), () => Mining.Data.Tor ?? WalletSetting("Tor") is { ValueKind: JsonValueKind.True }, () => GetSystemPowerStatus(out var p) && p.Plugged == 0, work);
        // Each network has its own validator key.
        Validator = new ValidatorService(Path.Combine(own, "validator", Net.Practice ? "practice" : Net.Chain), Path.Combine(_walletFolder, Net.Practice ? "practice" : Net.Chain), Net, Mining.NodeAsync, Mining.Note, () => Mining.Works);
        Mining.ProofAddress = () => Validator.ProofAddress;
        Mining.OwnPool = () => Validator.PoolKey;
        Mining.ValidatorOwner = () => Validator.Owner;
        // Before the window: nothing may start here.
        if (Far)
        {
            Vps = new Vps(Path.Combine(own, "vps", Net.Practice ? "practice" : Net.Chain), programs, Net, node, Mining, Validator) { KeyPath = test is not null ? Path.Combine(own, "miner-key") : Vps.KeyPlace(Net) };
            Vps.Load(Wallet);
            Lock = Vps.Lock;
        }
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(ApplyTheme);
        MainWindow = new MainWindow();
        if (e.Args.Contains("--minimized")) MainWindow.WindowState = WindowState.Minimized;
        MainWindow.Show();
        Mining.Begin();
        if (!Far) Mining.Opened(e.Args.Contains("--minimized"));
        Validator.Begin();
    }

    /// <summary>A choice that the person made in Bitgem Wallet and that holds here too.</summary>
    private static JsonElement? WalletSetting(string name)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(_walletFolder, "settings.json"))).TryGetProperty(name, out var v) ? v : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    public static void ApplyTheme()
    {
        var dark = (WalletSetting("Theme") is { ValueKind: JsonValueKind.String } t ? t.GetString() : "") switch
        {
            "dark" => true,
            "light" => false,
            _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0,
        };
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
    }

    [StructLayout(LayoutKind.Sequential)] private struct Power { public byte Plugged, Battery, Percent, Saver; public int Left, Full; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out Power p);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>While it mines, the computer does not go to sleep by itself. The screen still may.</summary>
    public static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001 : 0x80000000);
}
