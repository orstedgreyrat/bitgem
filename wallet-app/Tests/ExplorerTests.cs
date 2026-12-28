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
    public static int Bond(string bin, string root, bool closed = false)
    {
        try { BondAsync(bin, root, closed).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Bond): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task BondAsync(string bin, string root, bool closed)
    {
        var net = Network.Local;
        var (node, vault, s, w) = await StartAsync(bin, root, 0, "[regtest]\nfinalityheight=1\nfinalitystarttickets=1\n");
        try
        {
            var owner = WalletService.StakeOwner(w);
            await s.MineAsync(160 + net.Maturity, owner);
            await JoinCoinsAsync(s, w, owner);
            string Hex(string address) => Convert.ToHexStringLower(Bech32m.Read(address, net).Hash);
            string thief = Anybody(), reward = Anybody();
            if (closed)
            {
                // The same with a bond of the wallet's vault.
                owner = reward = s.AddVault(w, "").Address;
                await s.SendAsync(w, await s.PlanAsync(w, owner, 10_200 * Amount.Coin), "test");
                await s.MineAsync(1, thief);
                await s.RefreshAsync();
            }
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
            if (closed)
            {
                Swap("makebond", _ => "5320" + Hex(owner), "lock");
                await Refused("a bond with a weaker lock is refused", () => s.PlanBondAsync(w, r));
                Swap("makebond", x => x.Replace("f401c101", "f4014101"), "record");
                await Refused("a record that says gem1z for a vault is refused", () => s.PlanBondAsync(w, r));
            }
            Swap("makebond", x => x.Replace(Hex(owner), Hex(thief)), "record");
            await Refused("another owner is refused", () => s.PlanBondAsync(w, r));
            Swap("makename", x => x.Replace(Convert.ToHexStringLower("Emerald"u8), Convert.ToHexStringLower("Someone"u8)), "record");
            await Refused("another name is refused", () => s.PlanBondAsync(w, r));

            var plan = (await s.PlanBondAsync(w, r)).Plan;
            Check("only the owner's kind of coins pays", plan.Inputs.All(i => i.Vault == closed) && plan.Outputs.Count(o => o.Vault) == (closed ? 1 : 0));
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
            Check("the bond is being redeemed", own.Info.TryGetProperty("spendfrom", out var free));
            if (!closed) return;
            Check("before its time it cannot come back", await Told(() => s.PlanBondBackAsync(w, own)) != "");
            for (int left = free.GetInt32() - (await node.CallAsync("getblockcount")).GetInt32(); left > 0; left -= 200) await s.MineAsync(Math.Min(200, left), thief);
            await s.RefreshAsync();
            var had = w.Accounts.First(a => a.Vault).Total;
            var back = await s.PlanBondBackAsync(w, (await s.ValidatorAsync(w))!);
            await s.SendAsync(w, back, "test");
            await s.MineAsync(1, thief);
            await s.RefreshAsync();
            Check($"the bond comes back to the vault: {Amount.Format(back.Value)}", back.Address == owner && w.Accounts.First(a => a.Vault).Total == had + back.Value && back.Value > 9_500 * Amount.Coin);
        }
        finally { node.Far = null; await node.StopAsync(); node.Dispose(); vault.Dispose(); }
    }

    /// <summary>Tickets belong to the account that was chosen for them, and come back to it.</summary>
    /// <param name="keep">Leave the folder with a validator and two accounts, for the test of the window.</param>
    public static int Tickets(string bin, string root, bool keep)
    {
        try { TicketsAsync(bin, root, keep).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Tickets): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task TicketsAsync(string bin, string root, bool keep)
    {
        var net = Network.Local;
        var (node, vault, s, w) = await StartAsync(bin, root, 0, "[regtest]\nfinalityheight=1\nfinalitystarttickets=1\n");
        try
        {
            var first = WalletService.StakeOwner(w);
            await s.MineAsync(170 + net.Maturity, first);
            await JoinCoinsAsync(s, w, first);
            await s.BondAsync(w, new ValidatorRequest(first, 180, 5, true, "Emerald Node", DateTime.UtcNow, first, 10_000), "test");
            await s.MineAsync(1, Anybody());
            await s.RefreshAsync();
            var savings = s.NewAccount(w, "Savings").Address;
            async Task Block(int n = 1) { await s.MineAsync(n, Anybody()); await s.RefreshAsync(); }
            await s.SendAsync(w, await s.PlanAsync(w, savings, 450 * Amount.Coin), "");
            await Block();
            if (keep) return;
            var validator = (await s.ValidatorAsync(w))!.Id;
            long On(string a) => w.Accounts.FirstOrDefault(x => x.Address == a)?.Available ?? 0;
            // Mined coins that become ready meanwhile do not change the total.
            long All(string a) => w.Accounts.First(x => x.Address == a).Total;
            var firstHad = All(first);

            var plan = await s.PlanTicketAsync(w, 300 * Amount.Coin, "7d", validator, savings);
            Check("only the chosen account pays for its tickets", plan.Address == savings && plan.Inputs.All(i => i.KeyHash.AsSpan().SequenceEqual(Bech32m.Decode(savings, net))));
            await s.SendAsync(w, plan, "");
            await Block();
            Check("the rest stays on it, and the other account does not change", On(savings) == 150 * Amount.Coin - plan.Fee && All(first) == firstHad);
            string told = "";
            try { await s.PlanTicketAsync(w, 200 * Amount.Coin, "7d", validator, savings); } catch (WalletException e) { told = e.Message; }
            Check("an account locks only what it has", told.Contains("Not enough GEM in Savings"));
            told = "";
            try { await s.PlanTicketAsync(w, 100 * Amount.Coin, "7d", validator, Anybody()); } catch (WalletException e) { told = e.Message; }
            Check("a foreign address cannot own the tickets", told.Contains("does not belong"));
            await s.SendAsync(w, await s.PlanTicketAsync(w, 100 * Amount.Coin, "7d", validator), "");
            await Block();
            var all = await s.TicketsAsync(w);
            Check("tickets of every account are listed, with their owner", all.Count == 2 && all.Single(t => t.Owner == savings).Tickets == 3 && all.Single(t => t.Owner == first).Tickets == 1);

            // Everything of the account locked or sent away, and the wallet restored from its words.
            await s.SendAsync(w, await s.PlanAsync(w, first, null, from: savings), "");
            await Block();
            using (var second = Vault.Create(Path.Combine(root, "second.dat"), "explorer test"))
            {
                var back = new WalletService(second, node, net);
                var again = back.Open(second.Add("Back", "ruby", vault.Entropy(w.Info), true));
                for (int i = 0; i < 50 && again.Searching; i++) await back.RefreshAsync();
                await back.RefreshAsync();
                Check("the words bring the tickets of every account back", (await back.TicketsAsync(again)).Select(t => t.Id).Order().SequenceEqual(all.Select(t => t.Id).Order()));
            }

            var mine = all.Single(t => t.Owner == savings);
            int height = (await node.CallAsync("getblockcount")).GetInt32();
            while (height < mine.End) { int n = Math.Min(200, mine.End - height); await s.MineAsync(n, Anybody()); height += n; }
            await s.RefreshAsync();
            mine = (await s.TicketsAsync(w)).Single(t => t.Owner == savings);
            var take = await s.PlanUnlockAsync(w, mine, height);
            await s.SendAsync(w, take, "");
            await Block();
            // No reward here: nobody signs for this validator, and then the network makes none.
            Check($"the GEM come back to the same account: {Amount.Format(take.Value)}", On(savings) == take.Value && take.Address == savings && take.Value == 300 * Amount.Coin + mine.Reward - take.Fee);
            Check("the ticket is gone from the list", (await s.TicketsAsync(w)).All(t => t.Owner == first));
        }
        finally { await node.StopAsync(); node.Dispose(); vault.Dispose(); }
    }

    private static async Task<string> Told(Func<Task> act) { try { await act(); return ""; } catch (WalletException e) { return e.Message; } }

    public static int VaultStake(string bin, string root, bool keep)
    {
        try { VaultStakeAsync(bin, root, keep).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Vault stake): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    /// <summary>Tickets of a vault: locked by both keys, found again from the words, and paid back to the vault.</summary>
    /// <summary>Vaults begin at a height: the open apps must not use them before it, and must find them by themselves after it.</summary>
    public static int VaultStart(string bin, string root)
    {
        try { VaultStartAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Vault start): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task VaultStartAsync(string bin, string root)
    {
        const int Start = 130;
        var net = Network.Local;
        Network.PracticeVaultHeight = Start;
        var (node, vault, s, w) = await StartAsync(bin, root, 0, $"[regtest]\nvaultheight={Start}\n");
        try
        {
            using var explorer = new Explorer(node, net);
            using var miner = new MiningService(node, net, "none", Path.Combine(root, "miner.json"), () => false, () => false);
            using var keys = vault.Keys(w.Info);
            string box = keys.VaultAddress(0, net), first = WalletService.StakeOwner(w), told = "";
            await s.MineAsync(Start - 2, first);
            await s.RefreshAsync();
            await explorer.RefreshAsync();
            Check("before the block there is no vault in the wallet", w.VaultAddress == "" && !s.CanAddVault(w) && w.Available > 0);
            try { await s.PlanAsync(w, box, Amount.Coin); } catch (WalletException e) { told = e.Message; }
            Check("a payment to one is refused, with the block: " + told, told.Contains("130"));
            told = "";
            try { miner.SetRedeem(box); } catch (WalletException e) { told = e.Message; }
            Check("the miner refuses one too", told.Contains("130"));
            // The node itself refuses it, whatever an app does.
            try { await node.CallAsync("sendrawtransaction", await RawToAsync()); told = ""; } catch (RpcException e) { told = e.Message; }
            Check("and so does the node: " + told, told.Length > 0);

            await s.MineAsync(1, first);
            await s.RefreshAsync();
            Check("one block before it there is still none", w.VaultAddress == "");
            await s.MineAsync(1, first);
            await s.RefreshAsync();
            Check("from the block on the open wallet has its vault", w.VaultAddress == box && s.CanAddVault(w));
            s.AddVault(w, "");
            await s.SendAsync(w, await s.PlanAsync(w, box, 5 * Amount.Coin), "test");
            await s.MineAsync(1, first);
            await s.RefreshAsync();
            Check("a payment arrives in it", w.Accounts.Single(a => a.Vault).Available == 5 * Amount.Coin);
            var id = await s.SendAsync(w, await s.PlanAsync(w, first, 2 * Amount.Coin, from: box), "test");
            await explorer.RefreshAsync();
            await s.MineAsync(1, first);
            await s.RefreshAsync();
            await explorer.RefreshAsync();
            var t = explorer.Index.Tx(id)!;
            Check($"the explorer shows both signatures: {t.Ins[0].Signature}", t.Ins.Count == 1 && t.Ins[0].Signature == "ML-DSA-44 + SLH-DSA" && t.Ins[0].Address == box && t.Outs.Any(o => o.Kind == "vault" && o.Address == box));
            var at = explorer.Index.Address(box)!.Value;
            Check("and the balance of the vault", at.Received - at.Sent == w.Accounts.Single(a => a.Vault).Available && at.Txs.Count == 2);
            miner.SetRedeem(box);
            miner.SetReward(box);
            Check("the miner takes the vault for a validator and its reward", miner.Data.Redeem == box && miner.Data.Reward == box);
            told = "";
            try { miner.SetAddress(box); } catch (WalletException e) { told = e.Message; }
            Check("mining itself pays an everyday address: " + told, told.Contains("1z"));
            var seed = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var pool = PoolOffer.Make(net, new PoolKey(Convert.ToHexStringLower(seed), Convert.ToHexStringLower([.. System.Security.Cryptography.SHA256.HashData(Mldsa.PublicKey(seed)).Reverse()]), box), 2, true, 1, 5);
            Check("the pool of a validator with a vault is taken, and one with a changed address is not", pool.Right(net) && !(pool with { PayTo = first }).Right(net));
        }
        finally { Network.PracticeVaultHeight = 0; vault.Dispose(); await node.StopAsync(); }

        // A payment to the vault that is made past the check of the app.
        async Task<string> RawToAsync()
        {
            var plan = await s.PlanAsync(w, Anybody(), Amount.Coin);
            var outs = plan.Outputs.Select(o => o.Value == Amount.Coin ? o with { Vault = true } : o).ToList();
            using var k = vault.Keys(w.Info);
            return Convert.ToHexStringLower(new Transaction(plan.Inputs, outs).Sign(_ => k.Seed(0, 0)));
        }
    }

    private static async Task VaultStakeAsync(string bin, string root, bool keep)
    {
        var net = Network.Local;
        var (node, vault, s, w) = await StartAsync(bin, root, 0, "[regtest]\nfinalityheight=1\nfinalitystarttickets=1\n");
        try
        {
            var first = WalletService.StakeOwner(w);
            await s.MineAsync(170 + net.Maturity, first);
            await JoinCoinsAsync(s, w, first);
            await s.BondAsync(w, new ValidatorRequest(first, 180, 5, true, "Emerald Node", DateTime.UtcNow, first, 10_000), "test");
            var box = s.AddVault(w, "").Address;
            async Task Block(int n = 1) { await s.MineAsync(n, Anybody()); await s.RefreshAsync(); }
            await Block();
            await s.SendAsync(w, await s.PlanAsync(w, box, 450 * Amount.Coin), "");
            await Block();
            if (keep) return;
            var validator = (await s.ValidatorAsync(w))!.Id;
            long On(string a) => w.Accounts.FirstOrDefault(x => x.Address == a)?.Available ?? 0;
            var plan = await s.PlanTicketAsync(w, 300 * Amount.Coin, "7d", validator, box);
            var raw = Convert.ToHexStringLower(plan.Outputs[0].Raw!);
            Check("the vault alone pays, and the lock is of the kind for vaults", plan.Address == box && plan.Inputs.All(i => i.Vault) && raw.StartsWith("5620"));
            await s.SendAsync(w, plan, "");
            await Block();
            Check("the rest stays in the vault", On(box) == 150 * Amount.Coin - plan.Fee);
            await s.SendAsync(w, await s.PlanTicketAsync(w, 100 * Amount.Coin, "7d", validator), "");
            await Block();
            var all = await s.TicketsAsync(w);
            Check("tickets of the vault and of others are listed", all.Count == 2 && all.Single(t => t.Owner == box).Tickets == 3 && all.Single(t => t.Owner == first).Tickets == 1);
            await s.SendAsync(w, await s.PlanAsync(w, first, null, from: box), "");
            await Block();
            using (var second = Vault.Create(Path.Combine(root, "second.dat"), "explorer test"))
            {
                var back = new WalletService(second, node, net);
                var again = back.Open(second.Add("Back", "ruby", vault.Entropy(w.Info), true));
                for (int i = 0; i < 50 && again.Searching; i++) await back.RefreshAsync();
                await back.RefreshAsync();
                Check("the words bring the vault's ticket back", (await back.TicketsAsync(again)).Select(t => t.Id).Order().SequenceEqual(all.Select(t => t.Id).Order()));
            }
            var mine = all.Single(t => t.Owner == box);
            int height = (await node.CallAsync("getblockcount")).GetInt32();
            while (height < mine.End - 2) { int n = Math.Min(200, mine.End - 2 - height); await s.MineAsync(n, Anybody()); height += n; }
            await s.RefreshAsync();
            mine = (await s.TicketsAsync(w)).Single(t => t.Owner == box);
            Check("the ticket counts for its validator", mine.Script.Length == 4 && mine.TxId is not null);
            // A payment that says the end has come does not help before it: the network looks at the height itself.
            var soon = await s.PlanUnlockAsync(w, mine, mine.End);
            Check("the network refuses it before its end", (await Told(() => s.SendAsync(w, soon, ""))).Contains("non-final"));
            soon = soon with { LockTime = (uint)height };
            Check("also when the payment is dated back", (await Told(() => s.SendAsync(w, soon, ""))).Contains("Locktime"));
            await Block(2); height += 2;
            var take = await s.PlanUnlockAsync(w, mine, height);
            // A thief with one of the two keys.
            foreach (var (name, part) in new[] { ("ML-DSA", 40), ("SLH-DSA", 10) })
            {
                using var keys = vault.Keys(w.Info);
                var signed = new Transaction(take.Inputs, take.Outputs, null, take.LockTime).Sign(_ => keys.VaultSeed(0));
                // The other signature is spoiled: 2 more bytes for the length and the item count stand in front of it.
                int at = Find(signed, part == 40 ? Mldsa.SignatureSize : Slhdsa.SignatureSize) + 100;
                signed[at] ^= 1;
                var said = (await node.CallAsync("testmempoolaccept", (object)new[] { Convert.ToHexStringLower(signed) }))[0];
                Check($"a ticket without a good {name} signature stays closed", !said.GetProperty("allowed").GetBoolean() && said.GetRawText().Contains($"Invalid {name} signature"));
            }
            await s.SendAsync(w, take, "");
            await Block();
            Check($"the GEM come back to the vault: {Amount.Format(take.Value)}", On(box) == take.Value && take.Address == box && take.Value == 300 * Amount.Coin + mine.Reward - take.Fee);
            Check("the ticket is gone from the list", (await s.TicketsAsync(w)).All(t => t.Owner == first));
        }
        finally { await node.StopAsync(); node.Dispose(); vault.Dispose(); }
    }

    /// <summary>Where the first witness item of this size begins.</summary>
    private static int Find(byte[] tx, int size)
    {
        for (int i = 0; i + 3 < tx.Length; i++) if (tx[i] == 0xfd && (tx[i + 1] | tx[i + 2] << 8) == size && i > 40) return i + 3;
        throw new Exception("no item of that size");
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
            await explorer.RefreshAsync();
            var came = explorer.History[^1];
            Check($"the chart shows their size as it came in: {came.IncomingVSize:0} vB/s", came.IncomingVSize > 0 && came.IncomingVSize <= waiting.Values.Sum(m => m.VSize) && came.Incoming > 0);
            await explorer.RefreshAsync();
            Check("and nothing when nothing came", explorer.History[^1].IncomingVSize == 0);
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
