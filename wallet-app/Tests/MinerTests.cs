// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Security.Cryptography;
using Bitgem.Wallet;

/// <summary>Mines real blocks on this computer for less than a minute. The chain "test" has the rules of the real network, with an easier start.</summary>
static class MinerTests
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _failed;
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
    private static async Task<bool> Until(Func<bool> done, double seconds) { var end = Clock.Elapsed.TotalSeconds + seconds; while (!done()) { if (Clock.Elapsed.TotalSeconds > end) return false; await Task.Delay(50); } return true; }

    public static int Run(string bin, string root) { try { RunAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); } Console.WriteLine($"FAILED IN TOTAL (Miner): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)"); return _failed; }

    private static async Task RunAsync(string bin, string root)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        var net = Network.Test;
        Node NewNode() => new(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
        var (node, battery) = (NewNode(), false);
        // A chain of its own from the first block, not the test network on the internet.
        Directory.CreateDirectory(Path.Combine(root, "node"));
        File.WriteAllText(Path.Combine(root, "node", "bitgem.conf"), "networkactive=0\n");
        // Somebody may mine on this computer meanwhile.
        var others = Process.GetProcessesByName("bitgem-miner").Select(p => p.Id).ToHashSet();
        var file = Path.Combine(root, "miner.json");
        var m = new MiningService(node, net, Path.Combine(bin, "bitgem-miner" + Exe), file, () => false, () => battery);
        try
        {
            var hash = RandomNumberGenerator.GetBytes(32);
            var error = ""; try { m.SetAddress(Bech32m.Encode("gemrt", hash)); } catch (WalletException e) { error = e.Message; }
            Check($"an address of another network is refused: {error}", error.Contains("another Bitgem network"));
            m.Start();
            Check("nothing starts without an address", !m.Wanted);
            m.SetAddress(Bech32m.Encode(net.Hrp, hash));
            m.SetThreads(MineMode.Alone, 16);
            m.Begin();
            m.Start();
            if (!await Until(() => m.State == MiningState.Mining, 30)) throw new Exception($"no mining after 30 s: {m.State}, {m.Problem}");
            Check("the memory is prepared", true);
            Check($"the first block needs 65,536 hashes on average: {m.Work:0}", Math.Abs(m.Work - 65537) < 3);
            Check($"the first block is found {m.LastRefusal}", await Until(() => m.Blocks.Count > 0 || m.LastRefusal is not null, 40) && m.LastRefusal is null);
            var b = m.Blocks[0];
            var block = await node.CallAsync("getblock", b.Hash, 2);
            var paid = block.GetProperty("tx")[0].GetProperty("vout")[0];
            Check($"it pays 65.27931634 GEM to the address: {paid.GetProperty("value")}", Amount.FromGem(paid.GetProperty("value").GetDecimal()) == b.Reward && b.Reward == 65_27931634 && paid.GetProperty("scriptPubKey").GetProperty("hex").GetString() == "5220" + Convert.ToHexStringLower(hash));
            Check($"speed is measured: {m.Speed:N0} hashes a second", await Until(() => m.Speed > 1000, 6));
            m.SetThreads(MineMode.Alone, 4);
            var fast = m.Speed;
            var slower = await Until(() => m.Speed > 0 && m.Speed < fast * 0.6, 12);
            Check($"fewer threads are slower: {m.Speed:N0}", slower);
            m.SetThreads(MineMode.Alone, 16);

            battery = true;
            Check("it pauses on battery", await Until(() => m.State == MiningState.Battery && m.Speed == 0, 4));
            battery = false;
            Check("and goes on", await Until(() => m.State == MiningState.Mining, 4));

            // Bitgem Wallet opens, and later closes.
            using (var wallet = NewNode())
            {
                await wallet.StartAsync(false);
                Check("another app takes over the node", await Until(() => !node.Own && m.State == MiningState.Mining, 8));
                Check("the blocks are still there", (await wallet.CallAsync("getblockcount")).GetInt32() >= 1);
                await wallet.StopAsync();
            }
            Check("when that app closes, mining starts a node of its own", await Until(() => node.Own && m.State == MiningState.Mining, 10));

            m.Stop();
            Check("stopping ends the engine", await Until(() => Process.GetProcessesByName("bitgem-miner").All(p => others.Contains(p.Id)), 4) && m.State == MiningState.Off);
            Check("the found blocks are remembered", new MiningService(node, net, "", file, () => false, () => false).Blocks.Count == m.Blocks.Count);
            await m.CloseAsync();
            Check("the node stops too", !node.InUse);
        }
        finally { m.Dispose(); try { if (node.Own) await node.StopAsync(); } catch (Exception) { } }
        Directory.Delete(root, true);
    }
}
