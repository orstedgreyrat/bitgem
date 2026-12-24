// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bitgem.Wallet;

static class EvmTests
{
    private static int _failed;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
    private static string Error(Action a) { try { a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static async Task<string> ErrorAsync(Func<Task> a) { try { await a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static BigInteger Big(ReadOnlySpan<byte> b) => new(b, true, true);
    private static readonly BigInteger E18 = BigInteger.Pow(10, 18);
    /// <summary>The words that every Ethereum developer tool uses for tests.</summary>
    private const string Junk = "test test test test test test test test test test test junk";

    private static void Vectors()
    {
        Check("Keccak-256, not SHA-3", Convert.ToHexStringLower(Secp256k1.Keccak([])) == "c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470" && Convert.ToHexStringLower(Secp256k1.Keccak("abc"u8)) == "4e03657aea45a94fc7d47ba826c8d667c0d1e6e33a64a036ec44f58fa12d6c45");
        Check("a function selector", Secp256k1.Keccak("transfer(address,uint256)"u8)[..4].SequenceEqual(EvmTransaction.Transfer("0x" + new string('1', 40), 1)[..4]));

        // BIP 32, official test vector 1.
        var seed = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        Check("BIP 32 official example", Convert.ToHexStringLower(Secp256k1.Derive(seed)) == "e8f32e723decf4051aefac8e2c93c9c5b214313817cdb01a1494b917c8436b35"
            && Convert.ToHexStringLower(Secp256k1.Derive(seed, 0x80000000, 1, 0x80000002, 2, 1000000000)) == "471b76e389e528d6de6d816857e012c5455051cad6660850e58372a6c3e6e7c8");
        using (var k = new KeyTree(RecoveryWords.ToEntropy(Junk)))
        {
            Check("the same words give the same address as in other wallets", EvmAddress.FromKey(k.EvmKey()) == "0xf39Fd6e51aad88F6F4ce6aB8827279cffFb92266");
            Check("and the same private key", Convert.ToHexStringLower(k.EvmKey()) == "ac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80");
        }
        // The example in EIP-155: Keccak, RLP and the deterministic signature together.
        var key = Enumerable.Repeat((byte)0x46, 32).ToArray();
        var hash = Secp256k1.Keccak(Rlp.List([Rlp.Number(9), Rlp.Number(20_000_000_000), Rlp.Number(21000), Rlp.Bytes(Enumerable.Repeat((byte)0x35, 20).ToArray()), Rlp.Number(E18), Rlp.Bytes([]), Rlp.Number(1), Rlp.Bytes([]), Rlp.Bytes([])]));
        Check("EIP-155 official example, hash", Convert.ToHexStringLower(hash) == "daf5a779ae972f972197303d7b574746c7ef83eadac0f2791ad23db92e4c8e53");
        var sig = Secp256k1.Sign(key, hash);
        Check("EIP-155 official example, signature", Big(sig.AsSpan(0, 32)) == BigInteger.Parse("18515461264373351373200002665853028612451056578545711640558177340181847433846")
            && Big(sig.AsSpan(32, 32)) == BigInteger.Parse("46948507304638947509940763649030358759909902576025900602547168820602576006531") && sig[64] == 0);
        string[] official = ["0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", "0xfB6916095ca1df60bB79Ce92cE3Ea74c37c5d359", "0xdbF03B407c01E7cD3CBea99509d93f8DDDC8C6FB", "0xD1220A0cf47c7B9Be7A2E6BA89F429762e7b9aDb"];
        Check("EIP-55 official addresses", official.All(a => EvmAddress.Parse(a, out var c) == a && c && EvmAddress.Parse(a.ToLowerInvariant(), out c) == a && !c));
        Check("a typing mistake in an address is found", Error(() => EvmAddress.Parse("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAeD")).Contains("typing mistake"));
        Check("wrong addresses are named", Error(() => EvmAddress.Parse("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4")).Contains("Bitcoin") && Error(() => EvmAddress.Parse("gem1zr2nxs8wah858s7epm5xdtsf0tm465ugdrns89pmvzldv04907xvs4d7juj")).Contains("Bitgem")
            && Error(() => EvmAddress.Parse("TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE")).Contains("Tron") && Error(() => EvmAddress.Parse("0x1234")).Contains("6 now") && Error(() => EvmAddress.Parse("0x" + new string('0', 40))).Contains("Nobody"));
        Check("keys outside the curve are refused", Error(() => EvmAddress.FromKey(new byte[32])) != "" && Error(() => EvmAddress.FromKey(Enumerable.Repeat((byte)255, 32).ToArray())) != "");
        var (eth, usdt) = (Asset.BuiltIn.First(a => a.Id == "eth"), Asset.BuiltIn.First(a => a.Symbol == "USDT" && a.Decimals == 6));
        Check("amounts", Units.Parse("1.5", eth) == E18 * 3 / 2 && Units.Parse("0.000001", usdt) == 1 && Units.Parse("1.1000000", usdt) == 1_100_000 && Units.Format(1_234_567_890_000, 6) == "1,234,567.89" && Units.Format(E18, 18) == "1.00" && Units.Format(1, 18) == "0.000000000000000001"
            && Units.Short(E18 + 1, 18) == "1.00" && Units.Short(1, 18) == "< 0.000001" && Units.Format(0, 18) == "0.00" && Units.Format(12, 0) == "12");
        Check("bad amounts are refused", new[] { "", "0", "-1", "1,5", "1.0000001", "abc", "1e3", ".", "1.2.3", "\u0663" }.All(t => Error(() => Units.Parse(t, usdt)) != ""));
        Check("QR codes are made of every kind of address", new[] { official[0], "gem1zr2nxs8wah858s7epm5xdtsf0tm465ugdrns89pmvzldv04907xvs4d7juj", "bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0", "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM" }.All(t => QrCode.Encode(t).Length == QrCode.Size * QrCode.Size));
    }

    /// <summary>One thread with a queue, like the window of the app has.</summary>
    internal sealed class OneThread : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _work = [];
        public override void Post(SendOrPostCallback d, object? state) => _work.Add((d, state));
        public static int Run(Func<Task<int>> main)
        {
            var c = new OneThread();
            SetSynchronizationContext(c);
            var t = main();
            t.ContinueWith(_ => c._work.CompleteAdding(), TaskScheduler.Default);
            foreach (var (d, state) in c._work.GetConsumingEnumerable()) d(state);
            return t.GetAwaiter().GetResult();
        }
    }
    public static int Run(string root) => OneThread.Run(() => RunAsync(root));
    public static int Live() => OneThread.Run(LiveAsync);

    private static async Task<int> RunAsync(string root)
    {
        root = Path.GetFullPath(root);
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        Vectors();
        Directory.CreateDirectory(root);
        try { await PaymentsAsync(root); }
        catch (Exception e) { _failed++; Console.WriteLine("FAIL  " + e); }
        Directory.Delete(root, true);
        Console.WriteLine($"FAILED IN TOTAL: {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    /// <summary>Tor must get the name of the server, so that nobody else is asked for its address.</summary>
    private static async Task TorAsync()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var asked = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync();
            var (s, b) = (c.GetStream(), new byte[300]);
            _ = await s.ReadAsync(b);
            await s.WriteAsync(new byte[] { 5, 0 });
            var n = await s.ReadAsync(b);
            return n > 5 && b[3] == 3 ? Encoding.ASCII.GetString(b, 5, b[4]) : "no name";
        });
        using var http = EvmService.Http($"socks5://127.0.0.1:{((System.Net.IPEndPoint)l.LocalEndpoint).Port}");
        try { using var r = await http.GetAsync("https://wallet-test.invalid/"); } catch (System.Net.Http.HttpRequestException) { }
        Check("with Tor, even the name of the server goes through Tor", await asked.WaitAsync(TimeSpan.FromSeconds(5)) == "wallet-test.invalid");
        l.Stop();
    }

    private static async Task PaymentsAsync(string root)
    {
        await TorAsync();
        var mock = new MockEvm(18599, false);
        _ = Task.Run(mock.RunAsync);
        var file = Path.Combine(root, "wallets.dat");
        var vault = Vault.Create(file, "test password");
        using var http = EvmService.Http();
        var evm = new EvmService(vault, mock.Url, http);
        var gem = new WalletService(vault, null!, Network.Local);
        var a = gem.Open(vault.Add("Main", "emerald", RecoveryWords.ToEntropy(Junk), true));
        var b = gem.Open(vault.Add("Second", "ruby", RandomNumberGenerator.GetBytes(16), false));
        Asset Of(string net, string symbol) => Asset.BuiltIn.First(x => x.Net?.Id == net && x.Symbol == symbol);
        var (eth, usdt, bnbUsdt, usdc, baseEth) = (Of("eth", "ETH"), Of("eth", "USDT"), Of("bsc", "USDT"), Of("base", "USDC"), Of("base", "ETH"));
        async Task Next(string net) { mock.Mine(net, 8); await evm.RefreshAsync(a, default); await evm.RefreshAsync(b, default); }
        foreach (var n in EvmNetwork.All) mock.Mine(n.Id, 10);

        mock.Fund("eth", "", a.EvmAddress, 2 * E18);
        mock.Fund("eth", usdt.Contract, a.EvmAddress, 100_000_000);
        mock.Fund("bsc", bnbUsdt.Contract, a.EvmAddress, 50 * E18);
        mock.Mine("bsc", 8);
        await Next("eth");
        Check("balances of four networks", a.NetProblems.Count == 0 && a.Coins["eth"] == 2 * E18 && a.Coins[usdt.Id] == 100_000_000 && a.Coins[bnbUsdt.Id] == 50 * E18 && a.Coins["pol"] == 0 && a.Coins.Count == 10);
        Check("what was there at first is one line per coin", a.Info.Evm.Count == 3 && a.Info.Evm.All(e => e.Kind == EvmKind.Found));
        await Next("eth");
        Check("nothing new, no new lines", a.Info.Evm.Count == 3 && b.Info.Evm.Count == 0);

        var p = await evm.PlanAsync(a, eth, b.EvmAddress, E18 / 2);
        Check($"a plan, fee at most {Units.Format(p.MaxFee, 18)} ETH", p.Gas == 21000 && p.MaxFee == 21000 * (BigInteger)61_000_000_000);
        var id = await evm.SendAsync(a, p, " Rent ");
        Check("it waits, with its note", a.Info.Evm[^1] is { Kind: EvmKind.Sent, State: EvmState.Waiting } && a.Info.Notes[id] == "Rent");
        await evm.RefreshAsync(a, default);
        Check("still waiting", a.Info.Evm[^1].State == EvmState.Waiting && a.Coins["eth"] == 2 * E18);
        // A second one while the first one still waits.
        var id2 = await evm.SendAsync(a, await evm.PlanAsync(a, usdt, b.EvmAddress, 40_000_000), "");
        Check("the next payment gets the next number", a.Info.Evm[^1].Nonce == 1 && id2 != id);
        Check("what is on its way cannot be sent again", (await ErrorAsync(() => evm.PlanAsync(a, usdt, b.EvmAddress, 61_000_000))).Contains("You have 60.00") && (await ErrorAsync(() => evm.PlanAsync(a, eth, b.EvmAddress, E18 * 3 / 2))).Contains("Not enough ETH"));
        await Next("eth");
        var fee = (21000 + 45000) * (BigInteger)31_000_000_000;
        Check("both arrive, to the last digit", a.Coins["eth"] == 2 * E18 - E18 / 2 - fee && a.Coins[usdt.Id] == 60_000_000 && b.Coins["eth"] == E18 / 2 && b.Coins[usdt.Id] == 40_000_000);
        Check("the real fees are shown", a.Info.Evm[^2].Fee + a.Info.Evm[^1].Fee == fee && a.Info.Evm[^1].State == EvmState.Done);
        Check("a payment and its fee are not a second line", a.Info.Evm.Count == 5 && b.Info.Evm.Count == 2 && b.Info.Evm.All(e => e.Kind == EvmKind.Received));
        mock.Fund("eth", usdt.Contract, a.EvmAddress, 5_000_000);
        await Next("eth");
        Check("income is found", a.Info.Evm[^1] is { Kind: EvmKind.Received } r && r.Value == 5_000_000 && r.Coin == usdt.Id);

        Check("a token without a coin for the fee is refused", (await ErrorAsync(() => evm.PlanAsync(a, bnbUsdt, b.EvmAddress, E18))).Contains("fee is paid in BNB"));
        Check("the contract of a token is refused as receiver", (await ErrorAsync(() => evm.PlanAsync(a, usdt, usdt.Contract, 1))).Contains("contract of USDT"));
        Check("the own address is refused", (await ErrorAsync(() => evm.PlanAsync(a, eth, a.EvmAddress, 1))).Contains("same wallet"));
        Check("an empty coin cannot be sent", (await ErrorAsync(() => evm.PlanAsync(a, baseEth, b.EvmAddress, null))).Contains("no ETH on Base"));

        // Base also charges for Ethereum. Everything is sent, and the rest stays below the highest fee.
        mock.Fund("base", "", a.EvmAddress, E18);
        mock.Fund("base", usdc.Contract, a.EvmAddress, 7_000_000);
        await Next("base");
        await evm.SendAsync(a, await evm.PlanAsync(a, usdc, b.EvmAddress, null), "");
        await Next("base");
        var all = await evm.PlanAsync(a, baseEth, b.EvmAddress, null);
        await evm.SendAsync(a, all, "");
        await Next("base");
        Check("everything can be sent", a.Coins[usdc.Id] == 0 && a.Coins["base"] < all.MaxFee && b.Coins["base"] == all.Value && b.Coins[usdc.Id] == 7_000_000 && a.Info.Evm.Count(e => e.Net == "base") == 4);

        // The connection breaks after the network took the payment.
        mock.Chains["eth"].BreakAfterSend = true;
        await evm.SendAsync(a, await evm.PlanAsync(a, eth, b.EvmAddress, E18 / 10), "");
        await Next("eth");
        Check("a broken connection does not lose or repeat a payment", a.Info.Evm[^1] is { State: EvmState.Done } && b.Coins["eth"] == E18 * 6 / 10);
        // The network forgets a payment: it is offered again.
        mock.Chains["eth"].Forgets = true;
        await evm.SendAsync(a, await evm.PlanAsync(a, eth, b.EvmAddress, E18 / 10), "");
        mock.Chains["eth"].Forgets = false;
        a.Info.Evm[^1].Time = DateTimeOffset.UtcNow.AddMinutes(-3);
        await evm.RefreshAsync(a, default);
        await Next("eth");
        Check("a forgotten payment is offered again", a.Info.Evm[^1] is { State: EvmState.Done } && b.Coins["eth"] == E18 * 7 / 10);
        // The network refuses: base fee far above what was planned.
        var late = await evm.PlanAsync(a, eth, b.EvmAddress, E18 / 10);
        mock.Chains["eth"].BaseFee *= 10;
        var lines = a.Info.Evm.Count;
        Check("a refused payment leaves nothing behind", (await ErrorAsync(() => evm.SendAsync(a, late, "x"))).Contains("nothing was sent") && a.Info.Evm.Count == lines && a.Info.Notes.Count == 1);
        mock.Chains["eth"].BaseFee /= 10;

        // The same key in another app.
        using var vault2 = Vault.Create(Path.Combine(root, "other.dat"), "test password");
        var gem2 = new WalletService(vault2, null!, Network.Local);
        var evm2 = new EvmService(vault2, mock.Url, http);
        var k = gem2.ImportAccount("Key", "amber", PrivateKey.Parse(gem.AccountKeyOf(a, "evm")), "evm");
        Check("an exported key opens the same address", k.EvmAddress == a.EvmAddress && k.ReceiveAddress == "" && EvmService.AssetsOf(k.Info).Count == 10);
        Check("the same key is refused twice", Error(() => gem2.ImportAccount("Key 2", "amber", PrivateKey.Parse(gem.AccountKeyOf(a, "evm")), "evm")).Contains("already here"));
        await evm2.RefreshAsync(k, default);
        await evm2.SendAsync(k, await evm2.PlanAsync(k, eth, b.EvmAddress, E18 / 10), "");
        await Next("eth");
        Check("a payment from another app is shown as that", a.Info.Evm[^1] is { Kind: EvmKind.Outside } o && o.Value == E18 / 10 + 21000 * (BigInteger)31_000_000_000);

        // Two payments with the same number: only one can happen.
        mock.Chains["eth"].Forgets = true;
        await evm.SendAsync(a, await evm.PlanAsync(a, eth, b.EvmAddress, E18 / 100), "");
        mock.Chains["eth"].Forgets = false;
        await evm2.RefreshAsync(k, default);
        await evm2.SendAsync(k, await evm2.PlanAsync(k, eth, b.EvmAddress, E18 / 50), "");
        mock.Mine("eth", 8);
        var lost = a.Info.Evm[^1];
        for (int i = 0; i < 6; i++) await evm.RefreshAsync(a, default);
        Check("a payment that was overtaken is marked", lost.State == EvmState.Failed && a.Coins["eth"] == k.Coins["eth"] - E18 / 50 - 21000 * (BigInteger)31_000_000_000);

        // Servers that a person did not choose.
        const string Dead = "http://localhost:1";
        a.NetProblems.Clear();
        await new EvmService(vault, _ => null, http, n => [Dead, mock.Url(n)]).RefreshAsync(a, default);
        Check("when the standard server cannot be reached, the second one is asked", a.NetProblems.Count == 0);
        await new EvmService(vault, _ => Dead, http, n => [mock.Url(n)]).RefreshAsync(a, default);
        Check("a server that the person chose is never replaced", a.NetProblems.Count == 4);
        // A payment that is done, but the first server has forgotten it.
        var gone = a.Info.Evm.Last(e => e is { Net: "eth", Kind: EvmKind.Sent, State: EvmState.Done });
        var kept = (gone.Fee, mock.Chains["eth"].Receipts[gone.Hash]);
        (gone.State, gone.Missing) = (EvmState.Waiting, 4);
        mock.Chains["eth"].Receipts.Remove(gone.Hash);
        await new EvmService(vault, _ => null, http, n => [mock.Url(n), Dead]).RefreshAsync(a, default);
        Check("a payment is not called failed while another server could know it", gone.State == EvmState.Waiting && gone.Unsure);
        (gone.State, gone.Fee, mock.Chains["eth"].Receipts[gone.Hash]) = (EvmState.Done, kept.Fee, kept.Item2);
        mock.Chains["pol"].Down = true;
        await evm.RefreshAsync(a, default);
        Check("a network that is down does not stop the others", a.NetProblems.Keys.Single() == "pol");
        mock.Chains["pol"].Down = false;
        Check("a server of another network is refused", (await ErrorAsync(() => evm.CheckServerAsync(EvmNetwork.All[0], mock.Url(EvmNetwork.All[1])))).Contains("another network") && (await ErrorAsync(() => evm.CheckServerAsync(EvmNetwork.All[0], "http://example.com"))).Contains("https"));

        var t = await evm.FindTokenAsync(EvmNetwork.All[0], "0x00000000000000000000000000000000000000aa");
        Check($"a token is found, and its name is cleaned: {t.Name}", t is { Symbol: "ODD", Decimals: 3, Name.Length: <= 24 });
        mock.Fund("eth", t.Contract, a.EvmAddress, 1500);
        var odd = evm.AddToken(a, t);
        await Next("eth");
        Check("an added token has its balance", a.Coins[odd.Id] == 1500 && EvmService.IsShown(a, odd) && EvmService.AssetsOf(b.Info).Count == 18 && Error(() => evm.AddToken(a, t)).Contains("already"));
        Check("no token at another address", (await ErrorAsync(() => evm.FindTokenAsync(EvmNetwork.All[0], b.EvmAddress))).Contains("no token"));

        static string Lines(WalletInfo w) => string.Join("\n", w.Evm.Select(e => $"{e.Coin} {e.Kind} {e.State} {e.Value} {e.Fee} {e.Time:O} {e.To} {e.Hash}"));
        vault.Dispose();
        vault.Save(); // as if work was still going on
        Check("a locked app sends nothing", (await ErrorAsync(() => evm.SendAsync(a, late, ""))).Contains("locked"));
        using var reread = Vault.Open(file, "test password");
        Check("everything is still there after a restart", Lines(reread.Wallets[0]) == Lines(a.Info) && reread.Wallets[0].Seen["eth"] == a.Coins["eth"] && reread.Wallets[0].Tokens.Count == 1);
        using var reread2 = Vault.Open(Path.Combine(root, "other.dat"), "test password");
        Check("an imported key is still of its network", reread2.Wallets[0] is { HasGem: false, HasEvm: true });
        // A file of the first versions, which used test networks. Their activity must not mix with real coins.
        var early = reread.Wallets[0];
        (early.Networks, early.SeenBlock["sol"], early.Btc.Tip, early.NextReceive) = (0, long.MaxValue, 5, 3);
        reread.Save();
        using var moved = Vault.Open(file, "test password");
        Check("what was from test networks is gone, and the wallet itself stays", moved.Wallets[0] is { Networks: 1, Evm.Count: 0, Seen.Count: 0, SeenBlock.Count: 0, Tokens.Count: 0, Btc.Tip: 0, NextReceive: 3, Name: "Main" } m && m.Notes.Count == early.Notes.Count && moved.Entropy(m).AsSpan().SequenceEqual(RecoveryWords.ToEntropy(Junk)));
    }

    /// <summary>The real networks: tokens, fees, and real transactions of other people that this code must be able to rebuild.</summary>
    private static async Task<int> LiveAsync()
    {
        using var http = EvmService.Http();
        var folder = Path.Combine(Path.GetTempPath(), "bitgem-live-" + Guid.NewGuid().ToString("N"));
        using var vault = Vault.Create(Path.Combine(folder, "w.dat"), "test password");
        var evm = new EvmService(vault, _ => null, http);
        var w = new WalletService(vault, null!, Network.Local).Open(vault.Add("New", "ruby", RandomNumberGenerator.GetBytes(32), false));
        async Task<JsonElement> Ask(EvmNetwork n, string method, params object[] args)
        {
            using var r = await http.PostAsync(n.Server, new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = args }), Encoding.UTF8, "application/json"));
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return d.RootElement.TryGetProperty("result", out var x) ? x.Clone() : d.RootElement.GetProperty("error").Clone();
        }
        static BigInteger Num(string hex) => BigInteger.Parse("0" + hex[2..], NumberStyles.HexNumber);
        static BigInteger N(JsonElement e, string name) => Num(e.GetProperty(name).GetString()!);
        await evm.RefreshAsync(w, default);
        foreach (var (net, why) in w.NetProblems) Console.WriteLine($"      {net}: {why}");
        Check("a new wallet is empty on all networks", w.NetProblems.Count == 0 && w.Coins.Count == 10 && w.Coins.Values.All(v => v.IsZero));
        await Task.WhenAll(EvmNetwork.All.Select(async n =>
        {
            foreach (var a in Asset.BuiltIn.Where(a => a.Net == n && a.IsToken))
            {
                var t = await evm.FindTokenAsync(n, a.Contract);
                Check($"{a.Symbol} on {n.Name}: \"{t.Symbol}\", {t.Decimals} decimals", t.Symbol == a.Symbol && t.Decimals == a.Decimals && t.Contract == a.Contract);
            }
            // Rebuild what other people signed. The sender comes out only if every byte is right.
            int right = 0, tried = 0;
            var head = Num((await Ask(n, "eth_blockNumber")).GetString()!);
            for (int back = 10; back < 200 && tried < 10; back += 15)
            foreach (var block in await Task.WhenAll(Enumerable.Range(back, 15).Select(i => Ask(n, "eth_getBlockByNumber", "0x" + (head - i).ToString("x").TrimStart('0'), true))))
            {
                if (!block.TryGetProperty("transactions", out var list)) continue;
                foreach (var t in list.EnumerateArray().Where(t => t.GetProperty("type").GetString() == "0x2" && t.GetProperty("accessList").GetArrayLength() == 0 && t.GetProperty("to").ValueKind == JsonValueKind.String).Take(10 - tried))
                {
                    tried++;
                    var tx = new EvmTransaction(n.ChainId, (ulong)N(t, "nonce"), N(t, "maxPriorityFeePerGas"), N(t, "maxFeePerGas"), (ulong)N(t, "gas"), t.GetProperty("to").GetString()!, N(t, "value"), Convert.FromHexString(t.GetProperty("input").GetString()![2..]));
                    byte[] sig = [.. EvmTransaction.Word(N(t, "r")), .. EvmTransaction.Word(N(t, "s")), (byte)N(t, "v")];
                    if (EvmAddress.FromPublic(Secp256k1.Recover(sig, tx.SigningHash())).Equals(t.GetProperty("from").GetString(), StringComparison.OrdinalIgnoreCase)) right++;
                }
            }
            Check($"{n.Name}: {right} of {tried} real transactions are rebuilt exactly", tried > 0 && right == tried);
            // A payment from the empty wallet. The network reads it and refuses it for the only right reason.
            var coin = Asset.BuiltIn.First(a => a.Id == n.Id);
            var said = await ErrorAsync(() => evm.SendAsync(w, new(coin, "0x000000000000000000000000000000000000dEaD", 1, 21000, 21000, 200_000_000_000, 100_000_000_000), ""));
            Check($"{n.Name} understands a signed payment: {said}", said.Contains("insufficient funds", StringComparison.OrdinalIgnoreCase) && w.Info.Evm.Count == 0);
        }));
        vault.Dispose();
        Directory.Delete(folder, true);
        Console.WriteLine($"FAILED IN TOTAL: {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }
}
