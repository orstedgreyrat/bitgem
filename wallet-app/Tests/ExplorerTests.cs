// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Text.Json;
using System.Security.Cryptography;
using Bitgem.Explorer;
using Bitgem.Wallet;
using Stopwatch = System.Diagnostics.Stopwatch;

/// <summary>The block explorer: its own index must agree with the node to the last ors, also when the chain changes.</summary>
public static class ExplorerTests
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _failed;
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }

    public static int Run(string bin, string root)
    {
        try { RunAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Explorer): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    /// <summary>A node that somebody else has taken over (on a VPS) must not turn a bond into a payment to itself.</summary>
    public static int Bond(string bin, string root)
    {
        try { BondAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Bond): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task BondAsync(string bin, string root)
    {
        var net = Network.Local;
        var (node, vault, s, w) = await StartAsync(bin, root, 0, "[regtest]\nfinalityheight=1\nfinalitystarttickets=1\n");
        try
        {
            var owner = WalletService.StakeOwner(w);
            await s.MineAsync(160 + net.Maturity, owner);
            await JoinCoinsAsync(s, w, owner);
            string Hex(string address) => Convert.ToHexStringLower(Bech32m.Decode(address, net));
            string thief = Anybody(), reward = Anybody();
            var r = new ValidatorRequest(owner, 180, 5, true, "Emerald Node", DateTime.UtcNow, reward, 10_000);

            // Changes one field of one answer; everything else is the real node's.
            void Swap(string method, Func<string, string> change, string part)
            {
                Func<string, string?, CancellationToken, object?[], Task<JsonElement>> far = null!;
                far = async (m, wallet, stop, a) =>
                {
                    node.Far = null;
                    try
                    {
                        var answer = await node.CallAsync(m, wallet, stop, a);
                        if (m != method) return answer;
                        var o = System.Text.Json.Nodes.JsonNode.Parse(answer.GetRawText())!.AsObject();
                        var (old, now) = (o[part]!.GetValue<string>(), change(o[part]!.GetValue<string>()));
                        if (old == now) throw new Exception("nothing was swapped");
                        o[part] = now;
                        return JsonSerializer.SerializeToElement(o);
                    }
                    finally { node.Far = far; }
                };
                node.Far = far;
            }
            async Task Refused(string name, Func<Task> act)
            {
                string told = "";
                try { await act(); } catch (WalletException e) { told = e.Message; } finally { node.Far = null; }
                Check(name, told.StartsWith("The node did not make what was asked for"));
            }
            var theirs = "5320" + Hex(thief);
            Swap("makebond", _ => theirs, "lock");
            await Refused("a bond to somebody else's script is refused", () => s.PlanBondAsync(w, r));
            Swap("makebond", _ => "5220" + Hex(thief), "lock");
            await Refused("a payment in place of the bond is refused", () => s.PlanBondAsync(w, r));
            Swap("makebond", x => x.Replace(Hex(reward), Hex(thief)), "record");
            await Refused("another reward address is refused", () => s.PlanBondAsync(w, r));
            Swap("makebond", x => x.Replace(Hex(owner), Hex(thief)), "record");
            await Refused("another owner is refused", () => s.PlanBondAsync(w, r));
            Swap("makename", x => x.Replace(Convert.ToHexStringLower("Emerald"u8), Convert.ToHexStringLower("Someone"u8)), "record");
            await Refused("another name is refused", () => s.PlanBondAsync(w, r));

            await s.BondAsync(w, r, "test");
            await s.MineAsync(1, owner);
            await s.RefreshAsync();
            var own = (await s.ValidatorAsync(w))!;
            Check("an honest node's bond is made, with the reward address asked for", own.Owner == owner && own.Info.GetProperty("rewardaddress").GetString() == reward && own.Info.GetProperty("name").GetString() == "Emerald Node");

            Swap("makebondadd", _ => theirs, "lock");
            await Refused("adding GEM: somebody else's script is refused", () => s.PlanBondAddAsync(w, own, 100));
            var other = Convert.ToHexStringLower(Convert.FromHexString(own.Id).Reverse().ToArray());
            Swap("makebondadd", x => x.Replace(other, Hex(thief)), "record");
            await Refused("adding GEM to another validator is refused", () => s.PlanBondAddAsync(w, own, 100));
            await s.SendAsync(w, await s.PlanBondAddAsync(w, own, 100), "test");
            await s.MineAsync(1, owner);
            await s.RefreshAsync();
            own = (await s.ValidatorAsync(w))!;
            Check($"an honest node adds GEM: {own.Info.GetProperty("bond")}", own.Info.GetProperty("bond").GetDecimal() == 10_100);

            Swap("makebondorder", x => x[..^2] + "02", "record");
            await Refused("redeem in place of another order is refused", () => s.OrderBondAsync(w, own, "stoprenewing", "test"));
            foreach (var order in new[] { "stoprenewing", "renew", "redeem" })
            {
                await s.OrderBondAsync(w, own, order, "test");
                await s.MineAsync(1, owner);
                await s.RefreshAsync();
                Check($"an honest node's order works: {order}", true);
            }
            own = (await s.ValidatorAsync(w))!;
            Check("the bond is being redeemed", own.Info.TryGetProperty("spendfrom", out _));
        }
        finally { node.Far = null; await node.StopAsync(); node.Dispose(); vault.Dispose(); }
    }

    /// <summary>Mined coins are many and small: makes a few big ones, enough for a bond.</summary>
    internal static async Task JoinCoinsAsync(WalletService s, OpenWallet w, string owner)
    {
        await s.RefreshAsync();
        for (int i = 0; i < 2; i++) { await s.SendAsync(w, await s.PlanAsync(w, owner, null), "test"); await s.MineAsync(1, owner); await s.RefreshAsync(); }
    }

    private sealed record Setup(Node Node, Vault Vault, WalletService Service, OpenWallet Wallet);

    private static async Task<Setup> StartAsync(string bin, string root, int blocks, string conf = "")
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        Directory.CreateDirectory(Path.Combine(root, "node"));
        if (conf.Length > 0) File.WriteAllText(Path.Combine(root, "node", "bitgem.conf"), conf);
        var net = Network.Local;
        var node = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
        await node.StartAsync(false);
        var vault = Vault.Create(Path.Combine(root, "wallets.dat"), "explorer test");
        var info = vault.Add("Miner", "emerald", RandomNumberGenerator.GetBytes(32), false);
        var s = new WalletService(vault, node, net);
        var w = s.Open(info);
        await s.RefreshAsync();
        // Each block to a new address of the wallet, so that there are many coins to spend.
        for (int i = 0; i < blocks; i += 10)
        {
            await s.MineAsync(Math.Min(10, blocks - i), w.ReceiveAddress);
            await s.RefreshAsync();
        }
        return new(node, vault, s, w);
    }

    private static string Anybody() => Bech32m.Encode(Network.Local.Hrp, RandomNumberGenerator.GetBytes(32));

    /// <summary>A payment with a fee rate of our choice: the extra fee comes out of the change.</summary>
    private static async Task<(string Id, Payment P)> PayAsync(Setup x, string to, long value, double extraRate = 0)
    {
        var p = await x.Service.PlanAsync(x.Wallet, to, value);
        if (extraRate > 0 && p.UsesChange)
        {
            var mine = Bech32m.Decode(to, Network.Local);
            long extra = (long)(Transaction.VirtualSize(p.Inputs.Count, p.Outputs.Count) * extraRate);
            var outs = p.Outputs.Select(o => o.KeyHash.SequenceEqual(mine) || o.Value <= extra + 10_000 ? o : o with { Value = o.Value - extra }).ToList();
            var taken = p.Outputs.Sum(o => o.Value) - outs.Sum(o => o.Value);
            p = p with { Outputs = outs, Fee = p.Fee + taken };
        }
        return (await x.Service.SendAsync(x.Wallet, p, ""), p);
    }

    private static async Task RunAsync(string bin, string root)
    {
        var x = await StartAsync(bin, root, 110);
        try
        {
            using var explorer = new Explorer(x.Node, Network.Local);
            await explorer.RefreshAsync();
            var count = (await x.Node.CallAsync("getblockcount")).GetInt32();
            Check($"the index follows the node to block {count}", explorer.Index.Height == count && explorer.Index.TipHash == (await x.Node.CallAsync("getbestblockhash")).GetString());
            var b1 = explorer.Index.Block(1)!;
            Check($"a block of one miner pays one address: {Amount.Format(b1.Reward)} GEM", !b1.Pool && b1.Paid.Count == 1 && b1.Reward == 7253257371);

            var (alice, bob) = (Anybody(), Anybody());
            var (paid, plan) = await PayAsync(x, alice, 12 * Amount.Coin);
            var (fast, _) = await PayAsync(x, bob, 3 * Amount.Coin, 40);
            await explorer.RefreshAsync();
            var waiting = explorer.Mempool.ToDictionary(m => m.Id);
            Check("both payments wait in the mempool", waiting.ContainsKey(paid) && waiting.ContainsKey(fast));
            Check($"the fee rate is read in ors: {waiting[paid].Rate:0.##} and {waiting[fast].Rate:0.##} ors/vB", Math.Abs(waiting[paid].Rate - 10) < 0.5 && Math.Abs(waiting[fast].Rate - 50) < 1.5);
            var next = explorer.Upcoming;
            Check("the next block takes both, the better fee first", next.Count == 1 && next[0].Txs == 2 && next[0].MaxRate > 45 && next[0].MinRate < 11);
            Check("an address is unknown until its payment is in a block", explorer.Index.Address(alice) is null);

            await x.Service.ConfirmWaitingAsync();
            await explorer.RefreshAsync();
            var tx = explorer.Index.Tx(paid)!;
            Check("the payment is in the newest block", tx.Height == count + 1 && explorer.Mempool.Count == 0);
            Check($"its fee is exact: {tx.Fee} ors", tx.Fee == plan.Fee);
            Check("every input is signed with ML-DSA-44, with value and address", tx.Ins.All(i => i.Signature == "ML-DSA-44" && i.Value > 0 && i.Address is not null && i.WitnessBytes == Mldsa.SignatureSize + Mldsa.PublicKeySize));
            var a = explorer.Index.Address(alice);
            Check("the receiver's balance is exact", a is { Received: 12 * Amount.Coin, Sent: 0 } && a.Value.Txs.Single().Id == paid);
            var spent = tx.Ins[0];
            Check("the spent coin knows where it was spent", explorer.Index.Output(spent.PrevTx!, spent.PrevN)?.SpentBy == paid);
            var payer = explorer.Index.Address(spent.Address!)!.Value;
            var fromPayer = tx.Ins.Concat(explorer.Index.Tx(fast)!.Ins).Where(i => i.Address == spent.Address).Sum(i => i.Value);
            Check("the payer's address shows the coins coming and going", payer.Sent == fromPayer && payer.Received >= fromPayer && payer.Txs.Any(t => t.Id == paid));
            var tip = explorer.Index.Block(count + 1)!;
            Check($"the block counts its fees and rates: {tip.Fees} ors, {tip.MinRate:0.#}-{tip.MaxRate:0.#} ors/vB", tip.Txs == 3 && tip.Fees == explorer.Index.TxsOf(tip.Height).Sum(t => t.Fee) && tip.MaxRate > 45);

            // A reorganization: the newest block is taken back, its payments wait again.
            await x.Node.CallAsync("invalidateblock", tip.Hash);
            await explorer.RefreshAsync();
            Check("a block that left the chain leaves the index", explorer.Index.Height == count && explorer.Index.Tx(paid) is null && explorer.Index.Block(tip.Hash) is null);
            Check("the balances go back with it", explorer.Index.Address(alice) is null && explorer.Index.Output(spent.PrevTx!, spent.PrevN)?.SpentBy is null && explorer.Index.Address(spent.Address!)!.Value.Sent == 0);
            Check("its payments wait in the mempool again", explorer.Mempool.Any(m => m.Id == paid));
            await x.Node.CallAsync("reconsiderblock", tip.Hash);
            await explorer.RefreshAsync();
            Check("and come back when the block does", explorer.Index.TipHash == tip.Hash && explorer.Index.Address(alice)?.Received == 12 * Amount.Coin);
        }
        finally { await x.Node.StopAsync(); x.Node.Dispose(); x.Vault.Dispose(); }
    }

    /// <summary>A practice chain that keeps moving, to look at the explorer: payments every few seconds, a block every 30 seconds.</summary>
    public static int Demo(string bin, string root, int seconds)
    {
        DemoAsync(bin, root, seconds).GetAwaiter().GetResult();
        return 0;
    }

    private static async Task DemoAsync(string bin, string root, int seconds)
    {
        var x = await StartAsync(bin, root, 130);
        Console.WriteLine($"Demo chain ready. Node data: {Path.Combine(root, "node")}");
        var rnd = new Random(7);
        var people = Enumerable.Range(0, 12).Select(_ => Anybody()).ToList();
        var end = Clock.Elapsed.TotalSeconds + seconds;
        double nextBlock = Clock.Elapsed.TotalSeconds + 30;
        try
        {
            while (Clock.Elapsed.TotalSeconds < end)
            {
                try
                {
                    double[] rates = [0, 0, 1, 3, 8, 20, 60, 150];
                    await PayAsync(x, people[rnd.Next(people.Count)], (long)(rnd.NextDouble() * 40 * Amount.Coin) + Amount.Coin / 10, rates[rnd.Next(rates.Length)]);
                }
                catch (WalletException e) { Console.WriteLine("payment skipped: " + e.Message); }
                if (Clock.Elapsed.TotalSeconds >= nextBlock)
                {
                    await x.Service.MineAsync(1, rnd.Next(3) == 0 ? people[0] : x.Wallet.ReceiveAddress);
                    nextBlock = Clock.Elapsed.TotalSeconds + 30;
                }
                await x.Service.RefreshAsync();
                await Task.Delay(rnd.Next(1500, 4000));
            }
        }
        finally { await x.Node.StopAsync(); x.Node.Dispose(); x.Vault.Dispose(); }
    }
}
