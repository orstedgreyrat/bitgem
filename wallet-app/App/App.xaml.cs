// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Bitgem.Wallet.App;

public partial class App : Application
{
    public const string Title = "Bitgem Wallet";
    private Mutex? _single;
    public static Session Session { get; private set; } = null!;
    public static MainWindow Shell => (MainWindow)Current.MainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        QrView.Mark = CoinMark.Draw;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        Session.Net = Network.FromArgs(e.Args);
        var at = Array.IndexOf(e.Args, "--data");
        var folder = at >= 0 && at + 1 < e.Args.Length ? Path.GetFullPath(e.Args[at + 1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bitgem Wallet");
        _single = new Mutex(true, "BitgemWallet-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16], out var first);
        if (!first)
        {
            MessageBox.Show("Bitgem Wallet is already open.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            if (MainWindow is MainWindow m && m.IsLoaded) m.Tell("Something went wrong", x.Exception.Message);
            else { MessageBox.Show(x.Exception.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1); }
        };
        Session = new Session(folder);
        Session.Load();
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(ApplyTheme);
        MainWindow = new MainWindow();
        if (e.Args.Contains("--background")) Background.Apply(MainWindow);
        MainWindow.Show();
    }

    public static bool IsDark => Session.Settings.Theme switch
    {
        "dark" => true,
        "light" => false,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0,
    };

    public static void ApplyTheme() => Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Themes/{(IsDark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
}
