// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using Microsoft.Win32;

namespace Bitgem.Miner;

/// <summary>Whether Windows opens this app, minimized and on the network it is on now, when this user signs in.</summary>
public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Bitgem Miner";
    private static string Command => $"\"{Environment.ProcessPath}\" --minimized{(App.Net.Practice ? " --network practice" : "")}";

    public static bool On
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(Name) is string s && s.Equals(Command, StringComparison.OrdinalIgnoreCase); }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (value) k.SetValue(Name, Command); else k.DeleteValue(Name, false);
        }
    }
}
