// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;

namespace Bitgem.Wallet;

/// <summary>The vault on the real test network: mines with the command line miner to a throw-away wallet, then pays and stakes with it. Usage: testnet [folder] [miner program] [threads].</summary>
static class TestnetTests
{
    public static async Task<int> RunAsync(string bin, string root, string miner, string threads)
    {
        int failed = 0;
        var time = Stopwatch.StartNew();
        void Check(string what, bool ok) { if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {time.Elapsed.TotalMinutes,5:0.0} min  {what}"); }
        var net = Network.Test;
        Directory.CreateDirectory(root);
        using var vault = Vault.Create(Path.Combine(root, "wallets.dat"), "testnet test");
        var info = vault.Add("Test", "emerald", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), false);
        string first, box;
        using (var keys = vault.Keys(info)) box = keys.VaultAddress(0, net);
        using (var seed = vault.Keys(info)) first = Bech32m.Encode(net.Hrp, System.Security.Cryptography.SHA256.HashData(Mldsa.PublicKey(seed.Seed(0, 0))));
        Console.WriteLine($"everyday {first}\nvault {box}");
        using var work = Process.Start(new ProcessStartInfo(miner, ["--address", first, "--alone", "--threads", threads, "--network", "test", "--data", Path.Combine(root, "miner"), "--programs", bin]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        work.OutputDataReceived += (_, e) => { if (e.Data is { } l && l.Contains("lock")) Console.WriteLine("  miner: " + l.Trim()); };
        work.BeginOutputReadLine();
        var node = new Node(Path.Combine(bin, "bitgemd" + (OperatingSystem.IsWindows() ? ".exe" : "")), Path.Combine(root, "miner", "test", "node"), net);
        try
        {
            while (!await node.JoinAsync()) { if (work.HasExited) throw new Exception("the miner stopped"); await Task.Delay(500); }
            async Task<int> Height() => (await node.CallAsync("getblockcount")).GetInt32();
            async Task Until(int height) { while (await Height() < height) { if (work.HasExited) throw new Exception("the miner stopped"); await Task.Delay(1500); } }
            var s = new WalletService(vault, node, net);
            await Until(376);
            var w = s.Open(info);
            await s.RefreshAsync();
            if (await Height() is var now && now < net.VaultHeight)
            {
                string told = "";
                try { await s.PlanAsync(w, box, Amount.Coin); } catch (WalletException e) { told = e.Message; }
                Check($"at block {now} a vault is refused: {told}", told.Contains("400") && w.VaultAddress == "");
            }
            await Until(net.VaultHeight);
            await s.RefreshAsync();
            Check("from block 400 on the wallet has its vault", w.VaultAddress == box);
            s.AddVault(w, "");
            while (w.Available < 260 * Amount.Coin) { await Task.Delay(3000); await s.RefreshAsync(); if (work.HasExited) throw new Exception("the miner stopped"); }
            async Task In(string what, string id)
            {
                Console.WriteLine($"  {what}: {id}");
                for (; ; await Task.Delay(1500)) if ((await node.CallAsync("getrawmempool")).EnumerateArray().All(t => t.GetString() != id)) break;
                await s.RefreshAsync();
            }
            await In("everyday to vault", await s.SendAsync(w, await s.PlanAsync(w, box, 220 * Amount.Coin), "test"));
            Check("220 GEM arrive in the vault", w.Accounts.Single(a => a.Vault).Available == 220 * Amount.Coin);
            await In("vault to everyday", await s.SendAsync(w, await s.PlanAsync(w, first, 10 * Amount.Coin, from: box), "test"));
            Check("the vault pays 10 GEM", w.Accounts.Single(a => a.Vault).Available is var left && left < 210 * Amount.Coin && left > 209 * Amount.Coin);
            const string validator = "c331444720a2d967618e1513e5c0634ed3ad490c79156f64cb5d6ea3f42bfd39"; // the one of the test network
            await In("ticket of the vault", await s.SendAsync(w, await s.PlanTicketAsync(w, 100 * Amount.Coin, "7d", validator, box), ""));
            var mine = (await s.TicketsAsync(w)).Single();
            Check($"a ticket of the vault is locked until block {mine.End}", mine.Owner == box && w.Accounts.Single(a => a.Vault).Available < 110 * Amount.Coin);
        }
        catch (Exception e) { Check(e.ToString(), false); }
        finally { try { await node.CallAsync("stop"); } catch { } await Task.Delay(4000); if (!work.HasExited) work.Kill(true); }
        Console.WriteLine($"FAILED IN TOTAL: {failed}");
        return failed;
    }
}
