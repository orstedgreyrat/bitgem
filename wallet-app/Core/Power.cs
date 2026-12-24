// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet;

public static class Power
{
    /// <summary>Linux: a laptop that runs on battery has no mains supply online. Computers without such a supply never count as on battery.</summary>
    public static bool LinuxOnBattery()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var mains = Directory.GetDirectories("/sys/class/power_supply").Where(d => File.Exists(Path.Combine(d, "type")) && File.ReadAllText(Path.Combine(d, "type")).Trim() == "Mains").ToList();
            return mains.Count > 0 && mains.All(d => File.Exists(Path.Combine(d, "online")) && File.ReadAllText(Path.Combine(d, "online")).Trim() == "0");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
