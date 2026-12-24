// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet;

/// <summary>
/// How many blocks a GEM payment waits before the wallet calls it final. Somebody who controls most of the
/// mining could rewrite the newest blocks and spend the same coins twice, but every block rewritten costs
/// about one block reward of work. So a payment waits until rewriting it costs a number of times its value
/// in block rewards. The receiver carries the risk, so the receiver chooses that number, from 1 to 100
/// (2 by default). This is a rule of the wallet, not of the network; exchanges and swaps may wait longer.
/// </summary>
public static class Finality
{
    public const int Fewest = 1, Highest = 100, Default = 2;
    /// <summary>Swaps wait like this, whatever the person chose for ordinary payments.</summary>
    public const int Swap = 3;

    /// <summary>Even a small payment waits this long: 6 blocks (30 minutes) per step, up to 48 blocks (4 hours).</summary>
    public static int Least(int times) => Math.Min(48, 6 * Clamp(times));

    /// <summary>A large payment waits at most this long: one day up to 3 times, then longer, up to one week.</summary>
    public static int Most(int times) => Math.Clamp(96 * Clamp(times), 288, 2016);

    public static int Blocks(long amount, long reward, int times = Default)
    {
        times = Clamp(times);
        return reward <= 0 ? Least(times) : (int)Math.Clamp(Math.Ceiling((double)times * Math.Abs(amount) / reward), Least(times), Most(times));
    }

    public static int Clamp(int times) => Math.Clamp(times, Fewest, Highest);

    /// <summary>For example "30 minutes", "1.5 hours" or "7 days".</summary>
    public static string Time(int blocks, Network net)
    {
        var minutes = Math.Max(1, blocks * net.BlockSeconds / 60);
        if (minutes == 1) return "1 minute";
        if (minutes < 60) return $"{minutes} minutes";
        if (minutes < 24 * 60) { var h = minutes / 60.0; return h == 1 ? "1 hour" : $"{h:0.#} hours"; }
        var d = minutes / 1440.0;
        return d == 1 ? "1 day" : $"{d:0.#} days";
    }
}
