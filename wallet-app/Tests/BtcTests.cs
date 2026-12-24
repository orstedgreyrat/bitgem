// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Bitgem.Wallet;

static class BtcTests
{
    private static int _failed;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
    private static string Error(Action a) { try { a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static async Task<string> ErrorAsync(Func<Task> a) { try { await a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static byte[] Hex(string s) => Convert.FromHexString(s);
    private static byte[] Twice(byte[] b) => SHA256.HashData(SHA256.HashData(b));
    private const string Abandon = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
    private const string Shop = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4"; // the address of the BIP 173 example

    public static int Run(string root) => EvmTests.OneThread.Run(() => RunAsync(Path.GetFullPath(root)));
    public static int Live() => EvmTests.OneThread.Run(LiveAsync);

    private static void Vectors()
    {
        Check("RIPEMD-160 official example", Convert.ToHexStringLower(Secp256k1.Ripemd160("abc"u8)) == "8eb208f7e05d987a9b044a8e98c6b087f15a0bfc");
        using (var k = new KeyTree(RecoveryWords.ToEntropy(Abandon)))
        {
            string At(uint c, uint i) => BtcAddress.FromKey(k.BtcKey(c, i, BtcNetwork.Main), BtcNetwork.Main) + " " + BtcPrivateKey.Format(k.BtcKey(c, i, BtcNetwork.Main), BtcNetwork.Main);
            Check("BIP 84 official addresses and keys", At(0, 0) == "bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu KyZpNDKnfs94vbrwhJneDi77V6jF64PWPF8x5cdJb8ifgg2DUc9d"
                && At(0, 1) == "bc1qnjg0jd8228aq7egyzacy8cys3knf9xvrerkf9g Kxpf5b8p3qX56DKEe5NqWbNUP9MnqoRFzZwHRtsFqhzuvUJsYZCy" && At(1, 0) == "bc1q8c6fshw2dlwun7ekn9qwf37cu2rn755upcp6el KxuoxufJL5csa1Wieb2kp29VNdn92Us8CoaUG3aGtPtcF3AzeXvF");
            Check("a key can be read back", BtcPrivateKey.Parse("KyZpNDKnfs94vbrwhJneDi77V6jF64PWPF8x5cdJb8ifgg2DUc9d", BtcNetwork.Main).AsSpan().SequenceEqual(k.BtcKey(0, 0, BtcNetwork.Main)));
        }
        // The example in BIP 143: the hash that the second input signs.
        var preimage = Hex("0100000096b827c8483d4e9b96712b6713a7b68d6e8003a781feba36c31143470b4efd3752b0a642eea2fb7ae638c36f6252b6750293dbe574a806984b8e4d8548339a3bef51e1b804cc89d182d279655c3aa89e815b1b309fe287d9b2b55d57b90ec68a010000001976a9141d0f172a0ecb48aee1be1f2687d2963ae33f71a188ac0046c32300000000ffffffff863ef3e1a92afbfdb97f31ad0fc7683ee943e9abcf2501590ff8f6551f47e5e51100000001000000");
        static string Id(string s) => Convert.ToHexStringLower([.. Hex(s).Reverse()]);
        var tx = new BtcTransaction([new(Id("fff7f7881a8099afa6940d42d1e7f6362bec38171ea3edf433541db4e4ad969f"), 0, 625_000_000, ""), new(Id("ef51e1b804cc89d182d279655c3aa89e815b1b309fe287d9b2b55d57b90ec68a"), 1, 600_000_000, "")],
            [new(112_340_000, Hex("76a9148280b37df378db99f66f85c95a783a76ac7a6d5988ac")), new(223_450_000, Hex("76a9143bde42dbee7e4dbe6a21b2d50ce2f0167faa815988ac"))], 1, 17, [0xffffffee, 0xffffffff]);
        Check("BIP 143 official example", tx.SignatureHash(1, Hex("1d0f172a0ecb48aee1be1f2687d2963ae33f71a1")).AsSpan().SequenceEqual(Twice(preimage)));
        var ok = true;
        for (int i = 0; i < 300; i++)
        {
            var (key, hash) = (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
            byte[] sig = [.. BtcTransaction.Der(Secp256k1.Sign(key, hash)), 1];
            ok &= sig.Length <= 72 && MockBtc.Signed(sig, hash, BtcAddress.Compressed(Secp256k1.PublicKey(key)));
        }
        Check("300 signatures in the strict form", ok);
        string S(string a, BtcNetwork n) => Convert.ToHexStringLower(BtcAddress.Parse(a, n).Script);
        Check("official addresses of every kind", S("BC1QW508D6QEJXTDG4Y5R3ZARVARY0C5XW7KV8F3T4", BtcNetwork.Main) == "0014751e76e8199196d454941c45d1b3a323f1433bd6" && S("tb1qrp33g0q5c5txsp9arysrx4k6zdkfs4nce4xj0gdcccefvpysxf3q0sl5k7", BtcNetwork.Signet) == "00201863143c14c5166804bd19203356da136c985678cd4d27a1b8c6329604903262"
            && S("bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0", BtcNetwork.Main) == "512079be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798" && S("1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN2", BtcNetwork.Main).StartsWith("76a914") && S("3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy", BtcNetwork.Main).StartsWith("a914"));
        Check("wrong addresses are refused and named", Error(() => S("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BtcNetwork.Signet)).Contains("real Bitcoin network") && Error(() => S("1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN2", BtcNetwork.Signet)).Contains("real Bitcoin network")
            && Error(() => S("tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsy", BtcNetwork.Signet)).Contains("typing mistake") && Error(() => S("1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN3", BtcNetwork.Main)).Contains("typing mistake")
            && Error(() => S("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", BtcNetwork.Signet)).Contains("Ethereum") && Error(() => S("bc1p38j9r5y49hruaue7wxjce0updqjuyyx0kh56v8s25huc6995vvpql3jow4", BtcNetwork.Main)) != "" && Error(() => S("bc1zw508d6qejxtdg4y5r3zarvaryvaxxpcs", BtcNetwork.Main)).Contains("not supported"));
        Check("wrong keys are refused", Error(() => BtcPrivateKey.Parse("KyZpNDKnfs94vbrwhJneDi77V6jF64PWPF8x5cdJb8ifgg2DUc9d", BtcNetwork.Signet)).Contains("real Bitcoin network") && Error(() => BtcPrivateKey.Parse("KyZpNDKnfs94vbrwhJneDi77V6jF64PWPF8x5cdJb8ifgg2DUc9e", BtcNetwork.Main)).Contains("typing mistake") && Error(() => BtcPrivateKey.Parse("abc", BtcNetwork.Main)).Contains("52"));
    }

    private static async Task<int> RunAsync(string root)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        Vectors();
        Directory.CreateDirectory(root);
        try { await PaymentsAsync(root); }
        catch (Exception e) { _failed++; Console.WriteLine("FAIL  " + e); }
        Directory.Delete(root, true);
        Console.WriteLine($"FAILED IN TOTAL (Bitcoin): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task PaymentsAsync(string root)
    {
        var mock = new MockBtc(18598, false);
        _ = Task.Run(mock.RunAsync);
        var file = Path.Combine(root, "wallets.dat");
        var vault = Vault.Create(file, "test password");
        using var http = EvmService.Http();
        var btc = new BitcoinService(vault, () => mock.Url, http);
        var service = new WalletService(vault, null!, Network.Local);
        OpenWallet Add(string name, byte[] entropy, bool restored) { var o = service.Open(vault.Add(name, "ruby", entropy, restored)); btc.Open(o); return o; }
        async Task Read(OpenWallet x) { x.BtcAgain = default; await btc.RefreshAsync(x, default); }
        async Task Next() { mock.Mine(); foreach (var x in service.Wallets) await Read(x); }
        long Coins(OpenWallet x) => (long)x.Coins["btc"];

        var a = Add("Main", RandomNumberGenerator.GetBytes(16), false);
        var b = Add("Second", RandomNumberGenerator.GetBytes(16), false);
        await Next();
        var asked = mock.Asked;
        await Read(a);
        Check($"a new wallet is empty and asks little: {mock.Asked - asked} questions", a.NetProblems.Count == 0 && Coins(a) == 0 && mock.Asked - asked == 2);
        var first = a.BtcReceiveAddress;
        mock.Fund(first, 1_000_000);
        await Read(a);
        Check("income waits for a block", Coins(a) == 0 && a.BtcPending == 1_000_000 && a.BtcReceiveAddress != first && a.Info.Btc.Txs.Single() is { Height: 0, Outgoing: false, Value: 1_000_000, Other: Shop });
        Check("it cannot be sent before", (await ErrorAsync(() => btc.PlanAsync(a, b.BtcReceiveAddress, 1000))).Contains("waiting for a block"));
        await Next();
        Check("then it is ready", Coins(a) == 1_000_000 && a.BtcPending == 0 && a.Info.Btc.Txs.Single().Height == a.Info.Btc.Tip);
        mock.Fund(first, 500_000); // somebody uses the old address again
        await Next();
        Check("an old address keeps working", Coins(a) == 1_500_000);

        var p = await btc.PlanAsync(a, b.BtcReceiveAddress, 300_000);
        Check($"a plan, fee {p.Fee}", p.Fee == 2 * 141 && p.Inputs.Count == 1 && p.Outputs.Count == 2 && p.ChangeValue == 700_000 - p.Fee);
        var id = await btc.SendAsync(a, p, " Rent ");
        Check("the network has the same payment under the same number", mock.All[^1].Id == id && mock.All[^1].Fee == p.Fee && a.Info.Notes[id] == "Rent");
        Check($"the size for the fee is right: {mock.All[^1].Size}", mock.All[^1].Size is 140 or 141);
        Check("change can be used at once", Coins(a) == 1_200_000 - p.Fee && a.BtcPending == 0);
        await btc.SendAsync(a, await btc.PlanAsync(a, b.BtcReceiveAddress, 1_100_000), "");
        Check("the next payment uses it", mock.All[^1].In.Count == 2);
        // Speed up: the same payment again with a higher fee. The network drops the first one.
        var slow = a.Info.Btc.Txs[^1];
        var had0 = Coins(a);
        Check($"a waiting payment can be sped up, now {btc.RateOf(slow):0.##} sat/vB", BitcoinService.CanSpeedUp(a, slow) && Error(() => btc.PlanSpeedUp(a, slow, btc.RateOf(slow))).Contains("higher than now"));
        var faster = btc.PlanSpeedUp(a, slow, 6);
        a.BtcAgain = default; await btc.RefreshAsync(a, default); // the list is read again while the window is open
        var fastId = await btc.SpeedUpAsync(a, slow, faster);
        Check($"the faster payment replaces the first, same amount and address: {mock.All.All(t => t.Id != slow.Id)} {mock.All[^1].Id == fastId} {mock.All[^1].Fee}={faster.Fee}>{slow.Fee} {faster.Value}={slow.ToOthers} {a.Info.Btc.Txs.Count(t => t.Height == 0 && t.Outgoing)} {Coins(a)}={had0 - (faster.Fee - slow.Fee)}", mock.All.All(t => t.Id != slow.Id) && mock.All[^1].Id == fastId && mock.All[^1].Fee == faster.Fee && faster.Fee > slow.Fee
            && faster.Value == slow.ToOthers && a.Info.Btc.Txs.All(t => t.Id != slow.Id) && Coins(a) == had0 - (faster.Fee - slow.Fee) && a.Info.Btc.Replaced.Contains(slow.Id));
        mock.Replaces = false;
        Check("a refused speed up changes nothing", (await ErrorAsync(() => btc.SpeedUpAsync(a, a.Info.Btc.Txs[^1], btc.PlanSpeedUp(a, a.Info.Btc.Txs[^1], 9)))).Contains("first one still waits") && a.Info.Btc.Txs[^1].Id == fastId);
        mock.Replaces = true;
        var rates = await btc.RatesAsync();
        Check($"three fees: {rates}", rates.Slow <= rates.Normal && rates.Normal <= rates.Fast && rates.Slow >= 1);
        await Next();
        var fees = mock.All[^1].Fee + p.Fee;
        Check("both arrive, to the last digit", Coins(a) == 100_000 - fees && Coins(b) == 1_400_000 && a.Info.Btc.Txs.Count == 4 && b.Info.Btc.Txs.Count == 2 && a.Info.Btc.Txs.Where(t => t.Outgoing).Sum(t => t.Value) == 1_400_000);
        Check("a change address is used once", mock.All.Where(t => t.Fee != 200).SelectMany(t => t.Out).Count(c => a.BtcOwn.ContainsKey(c.Address)) == a.Info.Btc.NextChange);

        Check("refusals", (await ErrorAsync(() => btc.PlanAsync(a, a.BtcReceiveAddress, 1000))).Contains("same wallet") && (await ErrorAsync(() => btc.PlanAsync(a, Shop, 100_000))).Contains("Not enough BTC") && (await ErrorAsync(() => btc.PlanAsync(a, Shop, 100))).Contains("smallest"));
        mock.Rate = 900;
        var other = new BitcoinService(vault, () => null, http, "http://localhost:1", mock.Url);
        a.BtcAgain = default;
        await other.RefreshAsync(a, default);
        Check($"when the standard server cannot be reached, the second one is asked {a.NetProblems.GetValueOrDefault("btc")}", a.NetProblems.Count == 0 && other.Standard == mock.Url);
        var own = new BitcoinService(vault, () => "http://localhost:1", http, "http://localhost:2", mock.Url);
        a.BtcAgain = default;
        await own.RefreshAsync(a, default);
        Check("a server that the person chose is never replaced", a.NetProblems.ContainsKey("btc") && own.Standard == "http://localhost:2");
        a.BtcAgain = default;
        await btc.RefreshAsync(a, default);
        var fresh = new BitcoinService(vault, () => mock.Url, http);
        Check("a crazy fee is refused", (await ErrorAsync(() => fresh.PlanAsync(a, Shop, 1000))).Contains("not believable"));
        mock.Rate = 2;
        foreach (var kind in new[] { Bech32m.EncodeSegwit("bc", 0, new byte[32]), "bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0", "1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN2", "3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy" }) await btc.SendAsync(a, await btc.PlanAsync(a, kind, 2000), "");
        Check("payments to every kind of address", mock.All[^4..].All(t => t.Out.Any(c => c.Value == 2000)));
        await Next();
        var most = await btc.PlanAsync(a, b.BtcReceiveAddress, null);
        await btc.SendAsync(a, most, "");
        await Next();
        Check("everything can be sent", Coins(a) == 0 && Coins(b) == 1_400_000 + most.Value && most.Outputs.Count == 1);
        var stale = await btc.PlanAsync(b, Shop, 10_000);
        await btc.SendAsync(b, stale, "");
        Check("a confirmed page sent twice does not pay twice", (await ErrorAsync(() => btc.SendAsync(b, stale, ""))).Contains("changed meanwhile"));
        await Next();

        var had = Coins(b);
        mock.BreakAfterSend = true;
        p = await btc.PlanAsync(b, Shop, 10_000);
        await btc.SendAsync(b, p, "");
        await Next();
        Check("a broken connection does not lose or repeat a payment", Coins(b) == had - 10_000 - p.Fee && b.Info.Btc.Txs[^1] is { Height: > 0, Raw: "" });
        mock.Forgets = true;
        id = await btc.SendAsync(b, await btc.PlanAsync(b, Shop, 11_000), "");
        mock.Forgets = false;
        b.Info.Btc.Txs[^1].Time = DateTimeOffset.UtcNow.AddMinutes(-3);
        await Read(b);
        Check("a forgotten payment is offered again", mock.All[^1].Id == id);
        await Next();
        mock.Down = true;
        had = Coins(b);
        p = p with { Inputs = (await PlanDown()).Inputs };
        async Task<BtcPayment> PlanDown() { mock.Down = false; var x = await btc.PlanAsync(b, Shop, 12_000); mock.Down = true; return x; }
        await Read(b);
        Check("a server that is down is named, and the balance stays", b.NetProblems.Keys.Single() == "btc" && Coins(b) == had);
        mock.Down = false;
        await Read(b);

        // The same words in another app.
        using var vault2 = Vault.Create(Path.Combine(root, "other.dat"), "test password");
        var (service2, btc2) = (new WalletService(vault2, null!, Network.Local), new BitcoinService(vault2, () => mock.Url, http));
        var c = service2.Open(vault2.Add("Copy", "amber", vault.Entropy(b.Info), true));
        btc2.Open(c);
        asked = mock.Asked;
        await btc2.RefreshAsync(c, default);
        Check($"the words bring everything back: {mock.Asked - asked} questions", Coins(c) == Coins(b) && c.Info.Btc.Txs.Count == b.Info.Btc.Txs.Count && c.Info.Btc.NextChange == b.Info.Btc.NextChange && c.BtcReceiveAddress == b.BtcReceiveAddress);
        // Both spend the same coin. Only one payment can happen.
        mock.Forgets = true;
        await btc.SendAsync(b, await btc.PlanAsync(b, Shop, 13_000), "");
        mock.Forgets = false;
        await btc2.SendAsync(c, await btc2.PlanAsync(c, Shop, 14_000), "");
        mock.Mine();
        await Read(b); await btc2.RefreshAsync(c, default); c.BtcAgain = default; await btc2.RefreshAsync(c, default);
        Check("a payment that was overtaken is marked", b.Info.Btc.Txs.Single(t => t.Failed).ToOthers == 13_000 && Coins(b) == Coins(c));

        for (int i = 0; i < 60; i++) mock.Fund(first, 1000 + i, false);
        await Next();
        await Read(a); await Read(a); // old addresses are asked in turns
        Check("60 payments on one address are all found", Coins(a) == Enumerable.Range(0, 60).Sum(i => 1000 + i));
        await btc.SendAsync(a, await btc.PlanAsync(a, Shop, null), "");
        Check($"60 coins in one payment, size {mock.All[^1].Size} for a fee of {mock.All[^1].Fee}", mock.All[^1].In.Count == 60 && mock.All[^1].Fee >= mock.All[^1].Size * 2);
        id = mock.Fund(a.BtcReceiveAddress, 7777);
        await Read(a);
        mock.Drop(id);
        await Read(a);
        Check("income that disappears before its block is not counted", a.BtcPending == 0 && a.Info.Btc.Txs.All(t => t.Id != id));
        mock.Fund(a.BtcReceiveAddress, 8888, true);
        await Next();
        var young = a.BtcPending;
        mock.Mine(120);
        await Read(a);
        Check("mined coins need 100 blocks", young == 8888 && Coins(a) == 8888);
        for (int i = 0; i < 18; i++) btc.NextAddress(a);
        Check("new addresses end before other wallets stop looking", Error(() => btc.NextAddress(a)).Contains("already 19"));
        mock.Fund(a.BtcReceiveAddress, 4444);
        await Next();
        Check("a far address is found", Coins(a) == 8888 + 4444);

        // One private key.
        var from = BitcoinService.AddressesOf(a)[0].Address;
        var k = service2.ImportBtc("Key", "ruby", BtcPrivateKey.Parse(btc.PrivateKeyOf(a, from), BitcoinService.Net));
        btc2.Open(k);
        await btc2.RefreshAsync(k, default);
        Check("an exported key brings the coins of its address", k.BtcReceiveAddress == from && Coins(k) == 8888 && EvmService.AssetsOf(k.Info).Single().IsBitcoin && k.ReceiveAddress == "" && k.EvmAddress == "");
        await btc2.SendAsync(k, await btc2.PlanAsync(k, Shop, 2000), "");
        mock.Mine();
        k.BtcAgain = default;
        await btc2.RefreshAsync(k, default);
        Check("its change returns to the same address", Coins(k) == 6888 - mock.All[^1].Fee && k.Info.Btc.Txs.Count == 2);
        Check("the same key is refused twice", Error(() => service2.ImportBtc("Key 2", "ruby", BtcPrivateKey.Parse(btc.PrivateKeyOf(a, from), BitcoinService.Net))).Contains("already here"));

        var before = JsonSerializer.Serialize(a.Info.Btc);
        vault.Dispose();
        Check("a locked app sends nothing", (await ErrorAsync(() => btc.SendAsync(a, p, ""))).Contains("locked"));
        using var reread = Vault.Open(file, "test password");
        Check("everything is still there after a restart", JsonSerializer.Serialize(reread.Wallets[0].Btc) == before);
    }

    /// <summary>The real network: its server, and real payments of other people whose signatures this code must be able to check.</summary>
    private static async Task<int> LiveAsync()
    {
        using var http = EvmService.Http(null, 30_000_000);
        var folder = Path.Combine(Path.GetTempPath(), "bitgem-live-" + Guid.NewGuid().ToString("N"));
        using var vault = Vault.Create(Path.Combine(folder, "w.dat"), "test password");
        var btc = new BitcoinService(vault, () => null, http);
        var service = new WalletService(vault, null!, Network.Local);
        var w = service.Open(vault.Add("New", "ruby", RandomNumberGenerator.GetBytes(32), false));
        btc.Open(w);
        await btc.RefreshAsync(w, default);
        Check($"a new wallet is empty, block {w.Info.Btc.Tip:N0} {w.NetProblems.GetValueOrDefault("btc")}", w.NetProblems.Count == 0 && w.Coins["btc"].IsZero && w.Info.Btc.Tip > 900_000);
        var url = btc.Standard;
        Console.WriteLine("      server: " + url);
        async Task<JsonDocument> Ask(string path) => JsonDocument.Parse(await http.GetStringAsync(url + path));
        int right = 0, tried = 0;
        var hash = await http.GetStringAsync(url + "/blocks/tip/hash");
        for (int n = 0; n < 8 && tried < 20; n++)
        {
            using (var list = await Ask($"/block/{hash}/txs/0"))
                foreach (var t in list.RootElement.EnumerateArray())
                {
                    var ins = t.GetProperty("vin").EnumerateArray().ToList();
                    if (ins.Any(i => i.GetProperty("is_coinbase").GetBoolean()) || !ins.Any(i => i.GetProperty("prevout").GetProperty("scriptpubkey_type").GetString() == "v0_p2wpkh")) continue;
                    var tx = new BtcTransaction([.. ins.Select(i => new BtcCoin(i.GetProperty("txid").GetString()!, i.GetProperty("vout").GetUInt32(), i.GetProperty("prevout").GetProperty("value").GetInt64(), ""))],
                        [.. t.GetProperty("vout").EnumerateArray().Select(o => new BtcOutput(o.GetProperty("value").GetInt64(), Hex(o.GetProperty("scriptpubkey").GetString()!)))], (uint)t.GetProperty("version").GetInt64(), t.GetProperty("locktime").GetUInt32(), [.. ins.Select(i => i.GetProperty("sequence").GetUInt32())]);
                    for (int i = 0; i < ins.Count && tried < 20; i++)
                    {
                        if (ins[i].GetProperty("prevout").GetProperty("scriptpubkey_type").GetString() != "v0_p2wpkh") continue;
                        var witness = ins[i].GetProperty("witness").EnumerateArray().Select(x => Hex(x.GetString()!)).ToList();
                        if (witness[0][^1] != 1) continue; // signs only a part
                        tried++;
                        if (MockBtc.Signed(witness[0], tx.SignatureHash(i, BtcAddress.Hash160(witness[1])), witness[1])
                            && Bech32m.EncodeSegwit("bc", 0, BtcAddress.Hash160(witness[1])) == ins[i].GetProperty("prevout").GetProperty("scriptpubkey_address").GetString()) right++;
                    }
                }
            using var block = await Ask($"/block/{hash}");
            hash = block.RootElement.GetProperty("previousblockhash").GetString()!;
        }
        Check($"{right} of {tried} real signatures are checked exactly", tried > 0 && right == tried);
        var plan = (await http.GetStringAsync(url + "/fee-estimates")).Contains("\"3\"");
        Check("the server knows the fees", plan);
        // A payment with a coin that does not exist. The network reads it and refuses it for the only right reason.
        var coin = new BtcCoin(new string('a', 64), 0, 100_000, w.BtcReceiveAddress);
        w.Info.Btc.Txs.Add(new() { Id = coin.TxId, Height = 1, Out = [coin] });
        var said = await ErrorAsync(async () => await btc.SendAsync(w, await btc.PlanAsync(w, Shop, 20_000), ""));
        Check($"the network understands a signed payment: {said}", said.Contains("missingorspent"));
        vault.Dispose();
        Directory.Delete(folder, true);
        Console.WriteLine($"FAILED IN TOTAL (Bitcoin): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }
}
