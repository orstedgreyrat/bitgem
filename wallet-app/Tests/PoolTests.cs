// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Bitgem.Wallet;

/// <summary>Mining together: rules of the share chain without mining, then three members on this computer for about half a minute.</summary>
static class PoolTests
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _failed;
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
    private static async Task<bool> Until(Func<bool> done, double seconds) { var end = Clock.Elapsed.TotalSeconds + seconds; while (!done()) { if (Clock.Elapsed.TotalSeconds > end) return false; await Task.Delay(100); } return true; }

    public static int Run(string bin, string root)
    {
        try { Rules(); RunAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Pool): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    internal static string NewAddress(Network net) => Bech32m.Encode(net.Hrp, RandomNumberGenerator.GetBytes(32));

    /// <summary>A share with outputs of our choice, without proof of work: the chain checks that part apart.</summary>
    private static Share Make(ShareChain chain, Network net, string address, uint time, Func<ShareInfo, long, List<(long, byte[])>>? pay = null)
    {
        var tip = chain.Tip;
        var info = new ShareInfo(tip?.Share.Id ?? "", chain.UncleChoice(tip), address, (tip?.Height ?? -1) + 1, chain.NextTarget(tip));
        var template = JsonSerializer.Deserialize<JsonElement>($$"""{"height":5,"coinbasevalue":7253257371,"transactions":[],"previousblockhash":"{{new string('1', 64)}}","stateroot":"{{new string('2', 64)}}","version":536870912,"curtime":{{time}},"bits":"207fffff","target":"7fffff0000000000000000000000000000000000000000000000000000000000"}""");
        var d = BlockDraft.From(template, r => pay?.Invoke(info, r) ?? chain.Payments(tip, info, r), time);
        return new Share { Info = info, Header = d.HeaderWith(1, new byte[32]), Coinbase = d.Coinbase, Branch = d.Branch };
    }

    private static void Rules()
    {
        var net = Network.Local;
        var chain = new ShareChain(net, new PoolRules(ShareSeconds: 10, Window: 6));
        var (a, b) = (NewAddress(net), NewAddress(net));
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600;
        for (int i = 0; i < 8; i++)
        {
            var s = Make(chain, net, i % 4 == 0 ? b : a, now + (uint)i * 10);
            var wrong = chain.Check(s, DateTime.UtcNow);
            if (wrong is not null) { Check($"an honest share is taken: {wrong}", false); return; }
            chain.Add(s, 0);
        }
        Check($"honest shares are taken: {chain.Tip!.Height + 1} shares", chain.Tip.Height == 7);
        var w = chain.Weights(chain.Tip.Parent, chain.Tip.Info);
        Check($"the window holds the last 6 shares: {w.Sum(x => (double)(x.Weight / ShareNode.Work(chain.Tip.Info.Target)))}", Math.Abs(w.Sum(x => (double)(x.Weight / ShareNode.Work(chain.Tip.Info.Target))) - 6) < 0.5);

        var greedy = Make(chain, net, a, now + 80, (info, r) => [(r, BlockDraft.PayTo(Bech32m.Decode(a, net))), (0, info.Commitment(net))]);
        Check($"a share that pays only its miner is refused: {chain.Check(greedy, DateTime.UtcNow)}", chain.Check(greedy, DateTime.UtcNow) is not null);
        var honest = Make(chain, net, a, now + 80);
        var other = new Share { Info = honest.Info with { Address = b }, Header = honest.Header, Coinbase = honest.Coinbase, Branch = honest.Branch };
        Check($"a share that names another miner than its coinbase is refused: {chain.Check(other, DateTime.UtcNow)}", chain.Check(other, DateTime.UtcNow) is not null);
        var easy = new Share { Info = honest.Info with { Target = honest.Info.Target * 4 }, Header = honest.Header, Coinbase = honest.Coinbase, Branch = honest.Branch };
        Check($"a share with an easier target is refused: {chain.Check(easy, DateTime.UtcNow)}", chain.Check(easy, DateTime.UtcNow) is not null);
        var late = Make(chain, net, a, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600);
        Check($"a share from the future is refused: {chain.Check(late, DateTime.UtcNow)}", chain.Check(late, DateTime.UtcNow)?.Contains("future") == true);
        Check($"an honest share is taken: {chain.Check(honest, DateTime.UtcNow) ?? "yes"}", chain.Check(honest, DateTime.UtcNow) is null);
        Check("on the real network, members named by others must have public addresses", PoolService.Acceptable("203.0.113.7:24446", Network.Main) && !PoolService.Acceptable("127.0.0.1:24446", Network.Main) && !PoolService.Acceptable("192.168.1.5:24446", Network.Main) && !PoolService.Acceptable("10.0.0.1:24446", Network.Main) && !PoolService.Acceptable("[fe80::1]:24446", Network.Main) && PoolService.Acceptable("[2001:db8::1]:24446", Network.Main) && PoolService.Acceptable("127.0.0.1:44446", Network.Local));
        Check("on the test network, computers of one home may mine together", PoolService.Acceptable("192.168.1.5:34446", Network.Test) && PoolService.Acceptable("10.0.0.1:34446", Network.Test) && !PoolService.Acceptable("127.0.0.1:34446", Network.Test));
    }

    /// <summary>
    /// Fairness with the real share time of 10 s: three members with 1, 2 and 4 threads mine for some minutes.
    /// Who finds a share is luck, but a share that is lost (neither in the chain nor an uncle) is work that does not count.
    /// </summary>
    public static int Fair(string bin, string root, int seconds)
    {
        try { FairAsync(bin, root, seconds).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Pool fairness): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task FairAsync(string bin, string root, int seconds)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        var net = Network.Local;
        var rules = new PoolRules(ShareSeconds: 10, Window: 2160, StartSpeed: 430);
        int[] threads = [1, 2, 4];
        var ports = threads.Select(_ => FreePort()).ToArray();
        var nodes = new List<Node>();
        var miners = new List<MiningService>();
        try
        {
            for (int i = 0; i < threads.Length; i++)
            {
                var node = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
                nodes.Add(node);
                // A Bitgem block about every 5 minutes, as on the real network.
                var m = new MiningService(node, net, Path.Combine(bin, "bitgem-miner" + Exe), Path.Combine(root, $"m{i}", "miner.json"), () => false, () => false, practiceWork: 130_000)
                { PoolRules = rules, LightEngine = true, PoolBind = IPAddress.Loopback, PoolPort = ports[i] };
                m.SetAddress(NewAddress(net));
                m.SetThreads(MineMode.Together, threads[i]);
                m.SetMode(MineMode.Together);
                m.Data.PoolPeers = i == 1 ? [] : [$"127.0.0.1:{ports[1]}"];
                miners.Add(m);
                m.Begin();
                m.Start();
                if (i == 0) await Until(() => node.Own, 15);
            }
            Check("all three mine together", await Until(() => miners.All(m => m.State == MiningState.Mining && m.Pool is not null && m.Pool.Peers >= 2), 30));
            var start = Clock.Elapsed.TotalSeconds;
            long[] hashes = new long[3];
            while (Clock.Elapsed.TotalSeconds - start < seconds)
            {
                await Task.Delay(5000);
                for (int i = 0; i < 3; i++) hashes[i] += (long)(miners[i].Speed * 5);
                Console.WriteLine($"       {Clock.Elapsed.TotalSeconds - start,4:0} s: share chain {miners[0].Pool!.Height + 1}, found " + string.Join(" / ", miners.Select(m => m.Log.Count(l => l.Text.StartsWith("Share ")))));
            }
            Check("all three have the same share chain", await Until(() => miners.Select(m => m.Pool!.TipId).Distinct().Count() == 1, 20));
            var allHashes = hashes.Sum();
            Console.WriteLine("       threads | hash part | found | in chain | uncle | lost | part of pool block");
            for (int i = 0; i < 3; i++)
            {
                var m = miners[i];
                int found = m.Log.Count(l => l.Text.StartsWith("Share "));
                var mine = m.Pool!.SharesOf(m.Data.Address);
                int chain = mine.Count(s => !s.Uncle), uncle = mine.Count(s => s.Uncle);
                Console.WriteLine($"       {threads[i],7} | {(double)hashes[i] / allHashes,9:P1} | {found,5} | {chain,8} | {uncle,5} | {found - chain - uncle,4} | {m.Pool.PartOf(m.Data.Address):P1}");
            }
            int lost = miners.Sum(m => m.Log.Count(l => l.Text.StartsWith("Share ")) - m.Pool!.SharesOf(m.Data.Address).Count);
            int total = miners.Sum(m => m.Log.Count(l => l.Text.StartsWith("Share ")));
            Check($"few shares are lost: {lost} of {total}", total > 0 && lost <= Math.Max(1, total / 20));
        }
        finally
        {
            foreach (var m in miners.AsEnumerable().Reverse()) { try { await m.CloseAsync(); } catch (Exception) { } m.Dispose(); }
            foreach (var n in nodes) { try { if (n.Own) await n.StopAsync(); } catch (Exception) { } n.Dispose(); }
        }
        Directory.Delete(root, true);
    }

    /// <summary>The pool of a validator: its fee, its list, and that nobody can change it. About half a minute.</summary>
    public static int Validators(string bin, string root)
    {
        try { FeeRules(); ValidatorsAsync(bin, root).GetAwaiter().GetResult(); } catch (Exception e) { Check(e.ToString(), false); }
        Console.WriteLine($"FAILED IN TOTAL (Pools of validators): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static PoolKey NewKey(Network net)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        return new(Convert.ToHexStringLower(seed), Convert.ToHexStringLower([.. SHA256.HashData(Mldsa.PublicKey(seed)).Reverse()]), NewAddress(net));
    }

    private static void FeeRules()
    {
        var net = Network.Local;
        var key = NewKey(net);
        var tag = PoolOffer.TagOf(key.Id, 3, key.PayTo);
        var rules = new PoolRules(ShareSeconds: 10, Window: 6, Tag: tag, Fee: 3, FeeTo: key.PayTo);
        var chain = new ShareChain(net, rules);
        var (a, b) = (NewAddress(net), NewAddress(net));
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600;
        for (int i = 0; i < 4; i++) { var s = Make(chain, net, i == 0 ? b : a, now + (uint)i * 10); if (chain.Check(s, DateTime.UtcNow) is { } wrong) { Check($"an honest share is taken: {wrong}", false); return; } chain.Add(s, 0); }
        var honest = Make(chain, net, a, now + 60);
        var outputs = honest.Outputs();
        var (all, script) = (outputs.Sum(o => o.Value), BlockDraft.PayTo(Bech32m.Decode(key.PayTo, net)));
        long fee = outputs.Where(o => o.Script.AsSpan().SequenceEqual(script)).Sum(o => o.Value);
        Check($"the validator gets 3% of the block: {fee} of {all}", fee == all / 100 * 3 && chain.Check(honest, DateTime.UtcNow) is null);
        string? With(PoolRules r) => chain.Check(Make(chain, net, a, now + 60, (info, reward) => { var other = new ShareChain(net, r); foreach (var n in chain.All()) other.Add(n.Share, 0); return other.Payments(other.Tip, info, reward); }), DateTime.UtcNow);
        Check($"a share without the fee is refused: {With(rules with { Fee = 0 })}", With(rules with { Fee = 0 }) is not null);
        Check($"a share with a larger fee is refused: {With(rules with { Fee = 5 })}", With(rules with { Fee = 5 }) is not null);
        Check($"a share that pays the fee to somebody else is refused: {With(rules with { FeeTo = b })}", With(rules with { FeeTo = b }) is not null);
        Check($"a share of the open pool does not count here: {With(rules with { Tag = "" })}", With(rules with { Tag = "" }) is not null);
        var offer = PoolOffer.Make(net, key, 3, true, 12, 48_300);
        Check("the offer of a validator is taken", offer.Right(net) && offer.Tag == tag);
        Check("an offer that somebody changed is refused", !(offer with { Fee = 5 }).Right(net) && !(offer with { PayTo = b }).Right(net) && !(offer with { Members = 13 }).Right(net) && !(offer with { Validator = NewKey(net).Id }).Right(net) && !offer.Right(Network.Test));
        Check("a fee above 5% is refused", !PoolOffer.Make(net, key, 6, true, 1, 1).Right(net));
        var board = new PoolBoard(net, _ => Task.FromResult<string?>(null));
        Check("somebody who is no validator does not get into the list", !board.TakeAsync(offer).Result && board.Open.Count == 0);
    }

    private static async Task ValidatorsAsync(string bin, string root)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        var net = Network.Local;
        var key = NewKey(net);
        var rules = new PoolRules(ShareSeconds: 1, Window: 60, StartSpeed: 400);
        int[] ports = [FreePort(), FreePort(), FreePort()];
        var nodes = new List<Node>();
        var miners = new List<MiningService>();
        try
        {
            // 0: the validator. 1: in the open pool. 2: looks for a pool and joins that of the validator.
            for (int i = 0; i < 3; i++)
            {
                var n = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
                nodes.Add(n);
                var m = new MiningService(n, net, Path.Combine(bin, "bitgem-miner" + Exe), Path.Combine(root, $"m{i}", "miner.json"), () => false, () => false, practiceWork: 2500)
                { PoolRules = rules, LightEngine = true, PoolBind = IPAddress.Loopback, PoolPort = ports[i], Names = id => Task.FromResult<string?>(id == key.Id ? "Test validator" : null) };
                m.SetAddress(NewAddress(net));
                m.SetMode(i == 1 ? MineMode.Together : MineMode.Validator);
                m.SetThreads(m.Mode, 2);
                m.SetThreads(MineMode.Pool, 2);
                // The one who looks only knows the member of the open pool, and that one nobody.
                m.Data.PoolPeers = i == 1 ? [] : [$"127.0.0.1:{ports[1]}"];
                if (i == 0) { m.OwnPool = () => key; m.SetPoolFee(5); }
                miners.Add(m);
                m.Begin();
                if (i < 2) m.Start();
                if (i == 0) await Until(() => n.Own, 15);
            }
            var (own, open, guest) = (miners[0], miners[1], miners[2]);
            guest.Browsing = true;
            Check("the validator mines alone, the other one in the open pool", await Until(() => own.State == MiningState.Mining && open.Pool is not null, 20) && own.Pool is null);
            await Task.Delay(3500);
            Check("a private pool is in nobody's list", guest.Board.Open.Count == 0);
            own.SetPublic(true);
            Check("a public pool shows up, over a member of another pool", await Until(() => guest.Board.Open.Count == 1, 15));
            var row = PoolLook.Rows(guest).Single();
            Check($"the list: {row.Title} | {row.Detail} | {row.Button}", row.Title == "Test validator" && row.Detail.Contains("fee 5%") && row.Button == "Join");
            Check("the validator sees that others can connect", await Until(() => own.Board.Reachable == true, 8));
            guest.Join(row.Offer, row.Title);
            guest.Start();
            Check("the guest is in the pool of the validator", await Until(() => guest.Pool is { Peers: 1 } p && p.Rules.Tag == own.Pool?.Rules.Tag, 15));
            Check("it does not mix with the open pool", open.Pool!.Peers == 0 && open.Pool.TipId != own.Pool!.TipId);
            Check($"both see two members: {string.Join(" | ", PoolLook.Own(own))}", await Until(() => own.MembersNow == 2 && guest.MembersNow == 2, 15));
            Check("a pool block pays the guest", await Until(() => guest.BlocksOf(MineMode.Pool).Count > 0 && own.BlocksOf(MineMode.Validator).Any(b => b.Pool), 25));
            if (guest.BlocksOf(MineMode.Pool).FirstOrDefault() is { } block)
            {
                var vout = (await nodes[0].CallAsync("getblock", block.Hash, 2)).GetProperty("tx")[0].GetProperty("vout").EnumerateArray().Select(o => (Value: (long)(o.GetProperty("value").GetDecimal() * Amount.Coin), Script: o.GetProperty("scriptPubKey").GetProperty("hex").GetString())).ToList();
                var fee = vout.Where(o => o.Script == "5220" + Convert.ToHexStringLower(Bech32m.Decode(key.PayTo, net))).Sum(o => o.Value);
                Check($"the validator got its 5%, straight from the block: {fee} of {vout.Sum(o => o.Value)}", fee == vout.Sum(o => o.Value) / 100 * 5);
            }
            Check($"the guest sees where it is: {PoolLook.Rows(guest).Single(r => r.On).Detail}", PoolLook.PoolHint(guest).Contains("Test validator"));
            own.SetPublic(false);
            Check("private again: it leaves the list", await Until(() => own.Pool is null && guest.Board.Open.Count == 0, 12));
            Check($"and the guest is told: {PoolLook.Rows(guest).Single().Detail}", PoolLook.Rows(guest).Single().Detail.Contains("Not open"));
        }
        finally
        {
            foreach (var m in miners.AsEnumerable().Reverse()) { try { await m.CloseAsync(); } catch (Exception) { } m.Dispose(); }
            foreach (var n in nodes) { try { if (n.Own) await n.StopAsync(); } catch (Exception) { } n.Dispose(); }
        }
        Directory.Delete(root, true);
    }

    /// <summary>A phone without a node: it gets its work from one member and gives the nonces of its shares back.</summary>
    private static async Task<string> PhoneAsync(string bin, Network net, int port, List<MiningService> miners)
    {
        var address = NewAddress(net);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var reader = new StreamReader(stream);
        var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\n" };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { t = "light", net = net.Hrp, address }));
        using var engine = new MiningEngine(Path.Combine(bin, "bitgem-miner" + Exe), 1, light: true);
        int works = 0, took = 0, refused = 0;
        var read = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    var m = JsonDocument.Parse(line).RootElement;
                    switch (m.GetProperty("t").GetString())
                    {
                        case "work": works++; engine.Job(m.GetProperty("id").GetString()!, Convert.FromHexString(m.GetProperty("header").GetString()!), BlockDraft.Number(m.GetProperty("target").GetString()!)); break;
                        case "took": if (m.GetProperty("share").GetBoolean()) took++; else refused++; break;
                    }
                }
            }
            catch (IOException) { }
        });
        var found = await Until(() =>
        {
            while (engine.Found.TryDequeue(out var f)) writer.WriteLine(JsonSerializer.Serialize(new { t = "found", id = f.Job, nonce = f.Nonce, randomx = Convert.ToHexStringLower(f.RandomX) }));
            return took >= 1;
        }, 25);
        Check($"a phone without a node mines through a member: {works} works, {took} shares taken, {refused} refused", found);
        Check("the shares of the phone count for its address", await Until(() => miners.All(m => m.Pool!.PartOf(address) > 0), 8));
        client.Close();
        return address;
    }

    private static int FreePort() { using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port; }

    private static async Task RunAsync(string bin, string root)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        // Somebody may mine on this computer meanwhile.
        var others = Process.GetProcessesByName("bitgem-miner").Select(p => p.Id).ToHashSet();
        var net = Network.Local;
        // Light engines do about 60 hashes a second for each thread: a share every second and a block about every 6 s.
        var rules = new PoolRules(ShareSeconds: 1, Window: 60, StartSpeed: 400);
        int[] threads = [1, 2, 4];
        var ports = threads.Select(_ => FreePort()).ToArray();
        var nodes = new List<Node>();
        var miners = new List<MiningService>();
        try
        {
            for (int i = 0; i < threads.Length; i++)
            {
                var node = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
                nodes.Add(node);
                var m = new MiningService(node, net, Path.Combine(bin, "bitgem-miner" + Exe), Path.Combine(root, $"m{i}", "miner.json"), () => false, () => false, practiceWork: 2500)
                { PoolRules = rules, LightEngine = true, PoolBind = IPAddress.Loopback, PoolPort = ports[i] };
                m.SetAddress(NewAddress(net));
                m.SetThreads(MineMode.Together, threads[i]);
                m.SetMode(MineMode.Together);
                // Only the first and the last know of the middle one. The rest they must find out.
                m.Data.PoolPeers = i == 1 ? [] : [$"127.0.0.1:{ports[1]}"];
                miners.Add(m);
                m.Begin();
                m.Start();
                if (i == 0) await Until(() => node.Own, 15); // one node for all
            }
            Check("all three mine together", await Until(() => miners.All(m => m.State == MiningState.Mining && m.Pool is not null), 20));
            Check("they find each other through the one they know", await Until(() => miners.All(m => m.Pool!.Peers >= 2), 12));
            Check("each pair has one connection", await Until(() => miners.All(m => m.Pool!.Peers == 2), 5));
            var grows = await Until(() => miners[0].Pool!.Height >= 16, 25);
            Check($"the share chain grows: {miners[0].Pool!.Height + 1} shares", grows);
            Check("all three have the same share chain", await Until(() => miners.Select(m => m.Pool!.TipId).Distinct().Count() == 1, 8));
            var phone = await PhoneAsync(bin, net, ports[1], miners);
            Check("the pool finds a block that pays the members", await Until(() => miners.Any(m => m.Blocks.Any(b => b.Pool)), 20));

            var block = miners.SelectMany(m => m.Blocks).First(b => b.Pool);
            var coinbase = (await nodes[0].CallAsync("getblock", block.Hash, 2)).GetProperty("tx")[0];
            var paid = coinbase.GetProperty("vout").EnumerateArray().Where(o => o.GetProperty("value").GetDecimal() > 0).Select(o => o.GetProperty("scriptPubKey").GetProperty("hex").GetString()!).ToHashSet();
            var members = miners.Select(m => m.Data.Address).Append(phone).Select(a => "5220" + Convert.ToHexStringLower(Bech32m.Decode(a, net))).ToList();
            Check($"one block pays several members: {paid.Count} of 4 (with the phone)", paid.Count >= 2 && paid.All(members.Contains));
            var parts = miners.Select(m => m.Pool!.PartOf(m.Data.Address)).ToList();
            foreach (var m in miners) Console.WriteLine($"       {m.Threads} threads: {m.Log.Count(l => l.Text.StartsWith("Share "))} shares found, {m.Speed:N0} H/s; " + string.Join("; ", m.Log.Where(l => l.Text.StartsWith("Refused") || l.Text.StartsWith("The node")).Select(l => l.Text).Distinct().Take(3)));
            Check($"parts follow the speed, 1/2/4 threads: {string.Join(" / ", parts.Select(p => $"{p:P0}"))}", parts[2] > parts[0] && parts.Sum() + miners[0].Pool!.PartOf(phone) is > 0.99 and < 1.01);
        }
        finally
        {
            foreach (var m in miners.AsEnumerable().Reverse()) { try { await m.CloseAsync(); } catch (Exception) { } m.Dispose(); }
            foreach (var n in nodes) { try { if (n.Own) await n.StopAsync(); } catch (Exception) { } n.Dispose(); }
        }
        Check("the engines stop", await Until(() => Process.GetProcessesByName("bitgem-miner").All(p => others.Contains(p.Id)), 5));
        Directory.Delete(root, true);
    }
}
