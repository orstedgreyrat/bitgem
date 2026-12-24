// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Bitgem.Wallet;

namespace Bitgem.Miner;

public partial class App : Application
{
    /// <summary>Changes to <see cref="Network.Main"/> on launch day, together with the wallet.</summary>
    public static Network Net { get; private set; } = Network.Local;
    public static MiningService Mining { get; private set; } = null!;
    public static ValidatorService Validator { get; private set; } = null!;
    /// <summary>This is Bitgem Miner VPS: everything runs on a VPS, and the app only shows and controls it. It comes with the engine for the VPS, the other one with the node for this computer.</summary>
    public static bool Far { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "node", Vps.PackageFile));
    public static string Title => Far ? "Bitgem Miner VPS" : "Bitgem Miner";
    /// <summary>Only in Bitgem Miner VPS.</summary>
    public static Vps Vps { get; private set; } = null!;
    public static IAppLock Lock { get; private set; } = null!;
    public static MainWindow Window { get; private set; } = null!;
    /// <summary>Only for tests: where the screenshots go.</summary>
    public static string? Shots { get; private set; }
    /// <summary>Only for tests of the VPS mode: address, user and the file with the password, with commas between.</summary>
    public static string? TestServer { get; private set; }
    public static bool TestTor { get; private set; }
    /// <summary>The Tor that this app downloads and runs, when no other Tor runs on the computer.</summary>
    public static TorService Tor { get; private set; } = null!;
    private static FileStream? _single;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>The wallets of this computer, in the same kind of file as Bitgem Wallet on Windows.</summary>
    public static MinerWallet Wallet { get; private set; } = null!;
    public static string WalletFolder { get; private set; } = "";

    public override void OnFrameworkInitializationCompleted()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        var args = desktop.Args ?? [];
        Net = Network.FromArgs(args);
        string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        // The same folder as bitgem-miner-cli, so that both share the settings and the node. Only one of them runs at a time.
        var data = Path.GetFullPath(Arg("--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Far ? ".bitgem-miner-vps" : ".bitgem-miner"));
        var test = Arg("--data") is not null;
        Directory.CreateDirectory(data);
        try { _single = new FileStream(Path.Combine(data, "miner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Console.Error.WriteLine($"{Title} already runs and uses {data}.");
            desktop.Shutdown(1);
            return;
        }
        RequestedThemeVariant = Arg("--theme") switch { "dark" => ThemeVariant.Dark, "light" => ThemeVariant.Light, _ => ThemeVariant.Default };
        // Only for tests: an easier practice block, less memory, screenshots.
        var work = test && int.TryParse(Arg("--practice-work"), out var n) && n > 0 ? n : MiningService.PracticeWork;
        Shots = test ? Arg("--shots") : null;
        TestServer = Shots is null ? null : Arg("--test-server");
        TestTor = Shots is not null && args.Contains("--test-tor");
        Tor = new TorService(data);
        var programs = Path.Combine(AppContext.BaseDirectory, "node");
        // The signatures of the validator, next to the node: the app is the only file that a person sees.
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Mldsa).Assembly, (name, _, _) => name == "bitgem-keys" ? System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(programs, "bitgem-keys.so")) : 0);
        var node = new Node(Path.Combine(programs, "bitgemd"), Path.Combine(data, Net.Practice ? "practice" : Net.Chain, "node"), Net);
        Wallet = new MinerWallet(WalletFolder = Path.Combine(data, Net.Practice ? "practice" : Net.Chain), node, Net);
        Mining = new MiningService(node, Net, Path.Combine(programs, "bitgem-miner"), Path.Combine(data, "miner.json"), () => Mining.Data.Tor == true, Power.LinuxOnBattery, work)
        {
            LightEngine = test && args.Contains("--light"),
        };
        if (test && Arg("--address") is { } address) Mining.SetAddress(address);
        Lock = new AppLock(Path.Combine(data, "miner-lock.json"));
        // Each network has its own validator key.
        Validator = new ValidatorService(Path.Combine(data, "validator", Net.Practice ? "practice" : Net.Chain), Path.Combine(data, Net.Practice ? "practice" : Net.Chain), Net, Mining.NodeAsync, Mining.Note, () => Mining.Works);
        Mining.ProofAddress = () => Validator.ProofAddress;
        Mining.OwnPool = () => Validator.PoolKey;
        Mining.ValidatorOwner = () => Validator.Owner;
        // Before the window: nothing may start here.
        if (Far)
        {
            Vps = new Vps(Path.Combine(data, "vps", Net.Practice ? "practice" : Net.Chain), programs, Net, node, Mining, Validator) { KeyPath = test ? Path.Combine(data, "miner-key") : Vps.KeyPlace(Net) };
            Vps.Load(Wallet);
            Lock = Vps.Lock;
        }
        desktop.MainWindow = Window = new MainWindow();
        if (args.Contains("--minimized")) Window.WindowState = WindowState.Minimized;
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        desktop.Exit += (_, _) => { Tor.Dispose(); _single?.Dispose(); };
        Mining.Begin();
        if (!Far) Mining.Opened(args.Contains("--minimized"));
        Validator.Begin();
        base.OnFrameworkInitializationCompleted();
    }
}
