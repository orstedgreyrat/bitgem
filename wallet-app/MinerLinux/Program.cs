// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using Avalonia;

namespace Bitgem.Miner;

internal static class Program
{
    // SSH asks this program for the password of a VPS, see Core/Vps.cs.
    [STAThread]
    public static int Main(string[] args) => Bitgem.Wallet.Vps.Askpass() ? 0 : BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
