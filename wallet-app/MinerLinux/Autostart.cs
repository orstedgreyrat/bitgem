// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Miner;

/// <summary>Whether the desktop opens this app, minimized and on the network it is on now, when this user signs in (freedesktop.org autostart).</summary>
public static class Autostart
{
    private static string Entry
    {
        get
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config)) config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(config, "autostart", "bitgem-miner.desktop");
        }
    }

    private static string Options => " --minimized" + (App.Net.Practice ? " --network practice" : "");

    public static bool On
    {
        get => File.Exists(Entry) && File.ReadLines(Entry).Any(l => l.StartsWith("Exec=") && l.EndsWith(Options));
        set
        {
            if (!value) { File.Delete(Entry); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(Entry)!);
            // Inside the quotes of an Exec line these four need a backslash, which the file itself doubles.
            var program = string.Concat(Environment.ProcessPath!.Select(ch => ch is '"' or '\\' or '$' or '`' ? "\\\\" + ch : ch == '%' ? "%%" : ch.ToString()));
            File.WriteAllText(Entry, $"[Desktop Entry]\nType=Application\nName=Bitgem Miner\nExec=\"{program}\"{Options}\nTerminal=false\n");
        }
    }
}
