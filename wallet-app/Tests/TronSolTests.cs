// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bitgem.Wallet;

/// <summary>Tron and Solana.</summary>
static class TronSolTests
{
    private static int _failed;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static void Check(string name, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
    private static string Error(Action a) { try { a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static async Task<string> ErrorAsync(Func<Task> a) { try { await a(); return ""; } catch (WalletException e) { return e.Message; } }
    private static byte[] Hex(string s) => Convert.FromHexString(s);
    private static string Hex(byte[] b) => Convert.ToHexStringLower(b);
    private const string Abandon = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
    private static Asset Of(string net, string symbol) => Asset.BuiltIn.First(x => x.Net?.Id == net && x.Symbol == symbol);

    public static int Run(string root) => EvmTests.OneThread.Run(() => RunAsync(Path.GetFullPath(root)));
    public static int Live() => EvmTests.OneThread.Run(LiveAsync);

    private static void Vectors()
    {
        // RFC 8032, tests 1 and 3.
        foreach (var (seed, pub, message, sig) in new[] {
            ("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60", "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", "", "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
            ("c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7", "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025", "af82", "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a") })
        {
            var made = Ed25519.Sign(Hex(seed), Hex(message));
            Check("Ed25519 official example", Hex(Ed25519.PublicKey(Hex(seed))) == pub && Hex(made) == sig);
            made[5] ^= 1;
            Check("a changed signature is not valid", !Ed25519.Verify(made, Hex(message), Hex(pub)) && !Ed25519.Verify(Hex(sig), [1], Hex(pub)));
        }
        // s + L is the same number modulo L. Such a second form of a signature must be refused.
        var good = Ed25519.Sign(new byte[32], "x"u8);
        var order = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        byte[] second = [.. good[..32], .. (new BigInteger(good.AsSpan(32), true) + order).ToByteArray(true).Concat(new byte[32]).Take(32)];
        Check("a second form of a signature is refused", Ed25519.Verify(good, "x"u8, Ed25519.PublicKey(new byte[32])) && !Ed25519.Verify(second, "x"u8, Ed25519.PublicKey(new byte[32])));
        var ten = Hex("000102030405060708090a0b0c0d0e0f");
        Check("SLIP-0010 official example", Hex(Ed25519.Derive(ten)) == "2b4be7f19ee27bbf30c667b642d5f4aa69fd169872f8fc3059c08ebae2eb19e7" && Hex(Ed25519.Derive(ten, 0)) == "68e0fe46dfb67e368c75379acec591dad19df3cde26e63b93a8e704f1dade7a3"
            && Hex(Ed25519.Derive(ten, 0, 1, 2, 2, 1000000000)) == "8f94d394a8e8fd6b1bc2f3f49f5c47e385281d5c17e65324b0f62483e37e8793");
        using (var k = new KeyTree(RecoveryWords.ToEntropy(Abandon)))
        {
            var (tron, sol) = (TronAddress.FromKey(k.AccountKey("trx")), SolAddress.FromKey(k.AccountKey("sol")));
            Check($"the same words give the same address as in other wallets: {tron}, {sol}", tron == "TUEZSdKsoDHQMeZwihtdoBiN46zxhGWYdH" && sol == "HAgk14JpMQLgt6rVgv7cBQFJWFto5Dqxi472uT3DKpqk");
            var key = SolPrivateKey.Format(k.AccountKey("sol"));
            Check($"a Solana key and back, {key.Length} characters", SolPrivateKey.Parse(key).AsSpan().SequenceEqual(k.AccountKey("sol")) && SolPrivateKey.Parse("[" + string.Join(", ", Base58.Decode(key)!) + "]").AsSpan().SequenceEqual(k.AccountKey("sol")));
            Check("a mistyped Solana key is refused", Error(() => SolPrivateKey.Parse(key[..^1] + (key[^1] == 'a' ? 'b' : 'a'))).Length > 0 && Error(() => SolPrivateKey.Parse("[1,2,300]")).Contains("not complete") && Error(() => SolPrivateKey.Parse(new string('a', 64))).Contains("right network"));
        }
        Check("a known Tron address", TronAddress.FromBytes(Hex("41a614f803b6fd780986a42c78ec9c7f77e6ded13c")) == "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t" && Hex(TronAddress.Bytes("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")) == "41a614f803b6fd780986a42c78ec9c7f77e6ded13c");
        const string t = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", s = "HAgk14JpMQLgt6rVgv7cBQFJWFto5Dqxi472uT3DKpqk", e = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", b = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        Check("a typing mistake in a Tron address is found", Error(() => TronAddress.Parse(t[..^1] + "u")).Contains("typing mistake") && Error(() => TronAddress.Parse("TR7")).Contains("3 now"));
        Check("wrong addresses are named", Error(() => TronAddress.Parse(e)).Contains("Ethereum") && Error(() => TronAddress.Parse(s)).Contains("Solana") && Error(() => SolAddress.Parse(t)).Contains("Tron") && Error(() => SolAddress.Parse(b)).Contains("Bitcoin") && Error(() => EvmAddress.Parse(s)).Contains("Solana"));
        Check("addresses that nobody can own are refused", Error(() => SolAddress.Parse(Base58.Encode(SolAddress.TokenAccount(SolAddress.Bytes(s), SolAddress.Bytes(MockSol.Usdc))))).Contains("No person") && Error(() => SolAddress.Parse(MockSol.System)).Contains("No person"));
        Check("base58 keeps zeros at the start", Base58.Encode(new byte[32]) == MockSol.System && Base58.Decode(MockSol.System)!.Length == 32);
    }

    private static async Task<int> RunAsync(string root)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        Vectors();
        Directory.CreateDirectory(root);
        try { await TronAsync(Path.Combine(root, "tron")); await SolanaAsync(Path.Combine(root, "sol")); }
        catch (Exception e) { _failed++; Console.WriteLine("FAIL  " + e); }
        Directory.Delete(root, true);
        Console.WriteLine($"FAILED IN TOTAL (Tron and Solana): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static string Lines(OpenWallet w) => string.Join("\n", w.Info.Evm.Select(e => $"{e.Coin} {e.Kind} {e.State} {e.Value} {e.Fee} {e.Until} {e.To} {e.Hash}"));

    private static async Task TronAsync(string root)
    {
        var mock = new MockTron(18597, false);
        _ = Task.Run(mock.RunAsync);
        var file = Path.Combine(root, "wallets.dat");
        var vault = Vault.Create(file, "test password");
        using var http = EvmService.Http();
        var tron = new TronService(vault, () => mock.Url, http);
        var service = new WalletService(vault, null!, Network.Local);
        var a = service.Open(vault.Add("Main", "emerald", RecoveryWords.ToEntropy(Abandon), true));
        var b = service.Open(vault.Add("Second", "ruby", RandomNumberGenerator.GetBytes(16), false));
        var (trx, usdt) = (Of("trx", "TRX"), Of("trx", "USDT"));
        async Task Next(int blocks = 3) { mock.Mine(blocks); await tron.RefreshAsync(a, default); await tron.RefreshAsync(b, default); }

        await Next();
        Check($"an address that was never used is empty {string.Join(" ", a.NetProblems.Values)}", a.NetProblems.Count == 0 && a.Coins["trx"] == 0 && a.Info.Evm.Count == 0);
        Check("nothing to send", (await ErrorAsync(() => tron.PlanAsync(a, trx, b.TronAddress, 1))).Contains("no TRX on Tron"));
        mock.Give("", a.TronAddress, 100_000_000);
        mock.Give(usdt.Contract, a.TronAddress, 50_000_000);
        await Next();
        Check("income is found", a.Coins["trx"] == 100_000_000 && a.Coins[usdt.Id] == 50_000_000 && a.Info.Evm.Count == 2 && a.Info.Evm.All(e => e.Kind == EvmKind.Received));

        var p = await tron.PlanAsync(a, trx, b.TronAddress, 10_000_000);
        Check("a new address costs 1.1 TRX, and the page says why", p.MaxFee == 1_100_000 && p.Extra.Contains("new on Tron"));
        var id = await tron.SendAsync(a, p, " Rent ");
        mock.Mine(); // in a block, but not deep enough
        await tron.RefreshAsync(a, default);
        Check("a payment in the newest block still waits, and is not taken for one of another app", a.Info.Evm.Count == 3 && a.Info.Evm[^1].State == EvmState.Waiting && a.Coins["trx"] == 88_900_000 && a.Info.Notes[id] == "Rent");
        await Next();
        Check("it arrives, to the last digit", a.Coins["trx"] == 88_900_000 && b.Coins["trx"] == 10_000_000 && a.Info.Evm.Count == 3 && a.Info.Evm[^1] is { State: EvmState.Done, Raw: "" } && a.Info.Evm[^1].Fee == 1_100_000);

        p = await tron.PlanAsync(a, trx, b.TronAddress, 5_000_000);
        Check("the first payments of a day are free", p.MaxFee == 0 && p.Extra.Contains("free"));
        await tron.SendAsync(a, p, "");
        await Next();
        p = await tron.PlanAsync(a, trx, b.TronAddress, 5_000_000);
        await tron.SendAsync(a, p, "");
        await Next();
        p = await tron.PlanAsync(a, trx, b.TronAddress, 5_000_000);
        Check($"later ones cost their size, {Units.Format(p.MaxFee, 6)} TRX", p.MaxFee > 0);
        await tron.SendAsync(a, p, "");
        await Next();
        Check("exactly as planned", a.Info.Evm[^1].Fee == p.MaxFee && a.Coins["trx"] == 73_900_000 - p.MaxFee);

        p = await tron.PlanAsync(a, usdt, b.TronAddress, 20_000_000);
        Check($"USDT, fee at most {Units.Format(p.MaxFee, 6)} TRX", p.MaxFee > 6_465_000 && p.MaxFee < 8_500_000 && p.FeeLimit == 64650 * 12 / 10 * 100);
        var before = a.Coins["trx"];
        await tron.SendAsync(a, p, "");
        Check("what is on its way cannot be sent again", (await ErrorAsync(() => tron.PlanAsync(a, usdt, b.TronAddress, 31_000_000))).Contains("You have 30.00"));
        await Next();
        Check("USDT arrives, and the real fee is lower than the limit", a.Coins[usdt.Id] == 30_000_000 && b.Coins[usdt.Id] == 20_000_000 && a.Info.Evm[^1].Fee < p.MaxFee && a.Coins["trx"] == before - a.Info.Evm[^1].Fee && a.Info.Evm.Count == 7);
        p = await tron.PlanAsync(a, usdt, b.TronAddress, 1_000_000);
        await tron.SendAsync(a, p, "");
        mock.Revert = true;
        await Next();
        mock.Revert = false;
        Check("a payment that the contract refuses costs its fee only", a.Info.Evm[^1] is { State: EvmState.Failed } f && f.Fee > 0 && a.Coins[usdt.Id] == 30_000_000 && a.Info.Evm.Count == 8);

        Check("refusals", (await ErrorAsync(() => tron.PlanAsync(a, trx, a.TronAddress, 1))).Contains("same wallet") && (await ErrorAsync(() => tron.PlanAsync(a, trx, usdt.Contract, 1))).Contains("contract of USDT")
            && (await ErrorAsync(() => tron.PlanAsync(a, trx, "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH", 1))).Contains("contract, not") && (await ErrorAsync(() => tron.PlanAsync(a, trx, b.TronAddress, 900_000_000))).Contains("Not enough TRX"));
        mock.Revert = true;
        Check("a payment that would fail is refused before", (await ErrorAsync(() => tron.PlanAsync(a, usdt, b.TronAddress, 1))).Contains("REVERT"));
        mock.Revert = false;
        mock.EnergyPrice = 9999;
        var fresh = new TronService(vault, () => mock.Url, http);
        Check("a crazy fee is refused", (await ErrorAsync(() => fresh.PlanAsync(a, usdt, b.TronAddress, 1))).Contains("not believable"));
        mock.EnergyPrice = 100;

        mock.BreakAfterSend = true;
        var had = b.Coins["trx"];
        await tron.SendAsync(a, await tron.PlanAsync(a, trx, b.TronAddress, 1_000_000), "");
        await Next();
        Check("a broken connection does not lose or repeat a payment", a.Info.Evm[^1].State == EvmState.Done && b.Coins["trx"] == had + 1_000_000);
        mock.Forgets = true;
        await tron.SendAsync(a, await tron.PlanAsync(a, trx, b.TronAddress, 2_000_000), "");
        mock.Forgets = false;
        a.Info.Evm[^1].Time = DateTimeOffset.UtcNow.AddMinutes(-1);
        a.Info.Evm[^1].Offered = default;
        await tron.RefreshAsync(a, default);
        await Next();
        Check("a forgotten payment is offered again", a.Info.Evm[^1].State == EvmState.Done && b.Coins["trx"] == had + 3_000_000);
        mock.Forgets = true;
        await tron.SendAsync(a, await tron.PlanAsync(a, trx, b.TronAddress, 2_000_000), "");
        mock.Forgets = false;
        before = a.Coins["trx"];
        mock.Give("", a.TronAddress, 7);
        await Next();
        var waits = a.Info.Evm[^1].State;
        mock.Skew = 200_000;
        await Next(); await Next();
        Check("a payment whose time is over is marked, and its coins are free again", waits == EvmState.Waiting && a.Info.Evm[^2].State == EvmState.Failed && a.Info.Evm[^1] is { Kind: EvmKind.Received } r && r.Value == 7 && a.Coins["trx"] == before + 7);
        await tron.SendAsync(a, await tron.PlanAsync(a, trx, b.TronAddress, null), "");
        await Next();
        Check("everything can be sent", a.Coins["trx"] == 0);

        mock.Down = true;
        await tron.RefreshAsync(b, default);
        Check("a server that is down is named, and the balance stays", b.NetProblems.Keys.Single() == "trx" && b.Coins["trx"] > 0);
        mock.Down = false;
        var token = await tron.FindTokenAsync("TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH");
        mock.Give(token.Contract, b.TronAddress, 1500);
        using (var evmHttp = EvmService.Http()) new EvmService(vault, _ => null, evmHttp).AddToken(b, token);
        await Next();
        Check($"another token: {token.Name}", token is { Symbol: "ODD", Decimals: 3 } && b.Coins["trx/" + token.Contract] == 1500 && EvmService.AssetsOf(b.Info)[^1] is { Custom: true, FeeSymbol: "TRX" });
        Check("no token at another address", (await ErrorAsync(() => tron.FindTokenAsync(b.TronAddress))).Contains("no token"));

        using var vault2 = Vault.Create(Path.Combine(root, "other.dat"), "test password");
        var service2 = new WalletService(vault2, null!, Network.Local);
        var k = service2.ImportAccount("Key", "amber", PrivateKey.Parse(service.AccountKeyOf(b, "trx")), "trx");
        await tron.RefreshAsync(k, default);
        Check("an exported key brings the coins of its address", k.TronAddress == b.TronAddress && k.EvmAddress == "" && k.SolAddress == "" && k.Coins["trx"] == b.Coins["trx"] && EvmService.AssetsOf(k.Info).All(x => x.NetId == "trx"));
        Check("the same key is refused twice", Error(() => service2.ImportAccount("Key 2", "amber", PrivateKey.Parse(service.AccountKeyOf(b, "trx")), "trx")).Contains("already here"));
        var lines = Lines(a);
        vault.Dispose();
        Check("a locked app sends nothing", (await ErrorAsync(() => tron.SendAsync(a, p, ""))).Contains("locked"));
        using var reread = Vault.Open(file, "test password");
        Check("everything is still there after a restart", Lines(new OpenWallet(reread.Wallets[0])) == lines);
    }

    private static async Task SolanaAsync(string root)
    {
        var mock = new MockSol(18596, false);
        _ = Task.Run(mock.RunAsync);
        var file = Path.Combine(root, "wallets.dat");
        var vault = Vault.Create(file, "test password");
        using var http = EvmService.Http();
        var solana = new SolanaService(vault, () => mock.Url, http);
        var service = new WalletService(vault, null!, Network.Local);
        var a = service.Open(vault.Add("Main", "emerald", RecoveryWords.ToEntropy(Abandon), true));
        var b = service.Open(vault.Add("Second", "ruby", RandomNumberGenerator.GetBytes(16), false));
        var c = service.Open(vault.Add("Third", "ruby", RandomNumberGenerator.GetBytes(16), false));
        var (sol, usdc) = (Of("sol", "SOL"), Of("sol", "USDC"));
        async Task Next(int blocks = 1) { mock.Mine(blocks); foreach (var w in service.Wallets) await solana.RefreshAsync(w, default); }

        await Next();
        Check($"an address that was never used is empty {string.Join(" ", a.NetProblems.Values)}", a.NetProblems.Count == 0 && a.Coins["sol"] == 0 && a.Coins[usdc.Id] == 0 && a.Info.Evm.Count == 0);
        mock.Give("", a.SolAddress, 1_000_000_000);
        mock.Give(usdc.Contract, a.SolAddress, 50_000_000);
        await Next();
        Check("income is found", a.Coins["sol"] == 1_000_000_000 && a.Coins[usdc.Id] == 50_000_000 && a.Info.Evm.Count == 2 && a.Info.Evm.All(e => e.Kind == EvmKind.Received));

        Check("a first payment that is too small is refused", (await ErrorAsync(() => solana.PlanAsync(a, sol, b.SolAddress, 1000))).Contains("at least 0.00089088 SOL"));
        var p = await solana.PlanAsync(a, sol, b.SolAddress, 200_000_000);
        var id = await solana.SendAsync(a, p, " Rent ");
        await solana.RefreshAsync(a, default);
        Check("it waits, with its note", p.MaxFee == 5200 && a.Info.Evm[^1].State == EvmState.Waiting && a.Info.Notes[id] == "Rent" && a.Coins["sol"] == 1_000_000_000);
        Check("exactly the same payment at once is not mixed up with the first", (await ErrorAsync(() => solana.SendAsync(a, p, ""))).Contains("a moment ago") && a.Info.Evm.Count == 3);
        await Next();
        Check("it arrives, to the last digit", a.Coins["sol"] == 799_994_800 && b.Coins["sol"] == 200_000_000 && a.Info.Evm[^1] is { State: EvmState.Done, Raw: "" } && a.Info.Evm[^1].Fee == 5200 && a.Info.Evm.Count == 3);

        p = await solana.PlanAsync(a, usdc, b.SolAddress, 20_000_000);
        Check("a receiver without a USDC account: the fee opens one, and the page says why", p.Opens && p.MaxFee == 21_000 + MockSol.TokenRent && p.Extra.Contains("no account for USDC"));
        await solana.SendAsync(a, p, "");
        Check("what is on its way cannot be sent again", (await ErrorAsync(() => solana.PlanAsync(a, usdc, b.SolAddress, 31_000_000))).Contains("You have 30.00"));
        await Next();
        Check("USDC arrives", a.Coins[usdc.Id] == 30_000_000 && b.Coins[usdc.Id] == 20_000_000 && a.Info.Evm[^1].Fee == p.MaxFee && a.Coins["sol"] == 799_994_800 - p.MaxFee && a.Info.Evm.Count == 4);
        p = await solana.PlanAsync(a, usdc, b.SolAddress, 5_000_000);
        await solana.SendAsync(a, p, "");
        await Next();
        Check("the second time costs the small fee only", !p.Opens && p.MaxFee == 11_000 && b.Coins[usdc.Id] == 25_000_000);
        await solana.SendAsync(a, await solana.PlanAsync(a, usdc, b.SolAddress, 25_000_000), "");
        lock (mock) mock.Holders.Values.First(h => h.Owner == a.SolAddress).Value -= 1; // gone before its turn came
        await Next();
        Check("a payment that fails costs its fee only", a.Info.Evm.Single(e => e.State == EvmState.Failed).Fee == 11_000 && a.Coins[usdc.Id] == 24_999_999 && b.Coins[usdc.Id] == 25_000_000);

        Check("refusals", (await ErrorAsync(() => solana.PlanAsync(a, sol, a.SolAddress, 1))).Contains("same wallet") && (await ErrorAsync(() => solana.PlanAsync(a, usdc, usdc.Contract, 1))).Length > 0
            && (await ErrorAsync(() => solana.PlanAsync(a, sol, b.SolAddress, 9_000_000_000))).Contains("Not enough SOL") && (await ErrorAsync(() => solana.PlanAsync(c, usdc, b.SolAddress, 1))).Contains("no USDC on Solana"));
        Check("a rest that is too small is refused", (await ErrorAsync(() => solana.PlanAsync(a, sol, b.SolAddress, a.Coins["sol"] - 5200 - 100))).Contains("Too little would stay"));
        mock.Give(usdc.Contract, c.SolAddress, 1);
        Check("a token without SOL for the fee is refused", (await ErrorAsync(() => solana.PlanAsync(c, usdc, b.SolAddress, 1))).Contains("fee is paid in SOL"));

        mock.BreakAfterSend = true;
        var had = b.Coins["sol"];
        await solana.SendAsync(a, await solana.PlanAsync(a, sol, b.SolAddress, 1_000_000), "");
        await Next();
        Check("a broken connection does not lose or repeat a payment", a.Info.Evm[^1].State == EvmState.Done && b.Coins["sol"] == had + 1_000_000);
        mock.Forgets = true;
        await solana.SendAsync(a, await solana.PlanAsync(a, sol, b.SolAddress, 2_000_000), "");
        mock.Forgets = false;
        (a.Info.Evm[^1].Time, a.Info.Evm[^1].Offered) = (DateTimeOffset.UtcNow.AddMinutes(-1), default);
        await solana.RefreshAsync(a, default);
        await Next();
        Check("a forgotten payment is offered again", a.Info.Evm[^1].State == EvmState.Done && b.Coins["sol"] == had + 3_000_000);
        mock.Forgets = true;
        await solana.SendAsync(a, await solana.PlanAsync(a, sol, b.SolAddress, 2_000_000), "");
        mock.Forgets = false;
        var lost = a.Info.Evm[^1];
        await Next();
        var waits = lost.State;
        await Next(200); await Next();
        Check("a payment whose time is over is marked", waits == EvmState.Waiting && lost.State == EvmState.Failed && lost.Fee.IsZero && b.Coins["sol"] == had + 3_000_000);
        var all = await solana.PlanAsync(a, sol, b.SolAddress, null);
        await solana.SendAsync(a, all, "");
        await Next();
        Check("everything can be sent", a.Coins["sol"] == 0 && b.Coins["sol"] == had + 3_000_000 + all.Value);

        using var vault2 = Vault.Create(Path.Combine(root, "other.dat"), "test password");
        var service2 = new WalletService(vault2, null!, Network.Local);
        var k = service2.ImportAccount("Key", "amber", SolPrivateKey.Parse(service.AccountKeyOf(b, "sol")), "sol");
        await solana.RefreshAsync(k, default);
        Check("an exported key brings the coins of its address", k.SolAddress == b.SolAddress && k.TronAddress == "" && k.Coins["sol"] == b.Coins["sol"] && EvmService.AssetsOf(k.Info).All(x => x.NetId == "sol"));
        var solana2 = new SolanaService(vault2, () => mock.Url, http);
        await solana2.SendAsync(k, await solana2.PlanAsync(k, sol, a.SolAddress, 100_000_000), "");
        await Next();
        Check("a payment from another app is shown as that", b.Info.Evm[^1] is { Kind: EvmKind.Outside } o && o.Value == 100_005_200 && a.Coins["sol"] == 100_000_000);
        await new SolanaService(vault, () => null, http, "http://localhost:1", mock.Url).RefreshAsync(b, default);
        Check("when the standard server cannot be reached, the second one is asked", b.NetProblems.Count == 0);
        mock.Down = true;
        await solana.RefreshAsync(b, default);
        Check("a server that is down is named, and the balance stays", b.NetProblems.Keys.Single() == "sol" && b.Coins["sol"] > 0);
        mock.Down = false;
        Check("a server of another network is refused", (await ErrorAsync(() => solana.CheckServerAsync("http://example.com"))).Contains("https"));
        var lines = Lines(a);
        vault.Dispose();
        Check("a locked app sends nothing", (await ErrorAsync(() => solana.SendAsync(a, p, ""))).Contains("locked"));
        using var reread = Vault.Open(file, "test password");
        Check("everything is still there after a restart", Lines(new OpenWallet(reread.Wallets[0])) == lines);
    }

    /// <summary>The real networks: tokens, fees, and real payments of other people that this code must be able to rebuild and check.</summary>
    private static async Task<int> LiveAsync()
    {
        using var http = EvmService.Http(null, 30_000_000);
        var folder = Path.Combine(Path.GetTempPath(), "bitgem-live-" + Guid.NewGuid().ToString("N"));
        using var vault = Vault.Create(Path.Combine(folder, "w.dat"), "test password");
        var w = new WalletService(vault, null!, Network.Local).Open(vault.Add("New", "ruby", RandomNumberGenerator.GetBytes(32), false));
        try { await Task.WhenAll(LiveTronAsync(http, vault, w), LiveSolanaAsync(http, vault, w)); }
        catch (Exception e) { _failed++; Console.WriteLine("FAIL  " + e); }
        vault.Dispose();
        Directory.Delete(folder, true);
        Console.WriteLine($"FAILED IN TOTAL (Tron and Solana): {_failed} ({Clock.Elapsed.TotalSeconds:0} s)");
        return _failed;
    }

    private static async Task<JsonElement> AskAsync(HttpClient http, string url, object body)
    {
        using var r = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        using var d = JsonDocument.Parse(await r.Content.ReadAsByteArrayAsync());
        return d.RootElement.Clone();
    }

    private static async Task LiveTronAsync(HttpClient http, Vault vault, OpenWallet w)
    {
        var tron = new TronService(vault, () => null, http);
        await tron.RefreshAsync(w, default);
        Check($"Tron: a new wallet is empty {w.NetProblems.GetValueOrDefault("trx")}", !w.NetProblems.ContainsKey("trx") && w.Coins["trx"].IsZero && w.Coins[Of("trx", "USDT").Id].IsZero);
        foreach (var a in Asset.BuiltIn.Where(a => a.Net == TronService.Net && a.IsToken))
        {
            var t = await tron.FindTokenAsync(a.Contract);
            Check($"{a.Symbol} on Tron: \"{t.Symbol}\", {t.Decimals} decimals", t.Symbol == a.Symbol && t.Decimals == a.Decimals && t.Contract == a.Contract);
        }
        int right = 0, tried = 0, coins = 0, calls = 0, opened = 0;
        var head = (await AskAsync(http, tron.Networks[0].Server + "/wallet/getblock", new { detail = false })).GetProperty("block_header").GetProperty("raw_data").GetProperty("number").GetInt64();
        for (int back = 5; back < 65 && (coins < 10 || calls < 10); back += 5)
        {
            var part = await Task.WhenAll(Enumerable.Range(back, 5).Select(i => AskAsync(http, tron.Networks[0].Server + "/wallet/getblock", new { id_or_num = (head - i).ToString(), detail = true })));
            foreach (var t in part.Where(x => x.TryGetProperty("transactions", out _)).SelectMany(x => x.GetProperty("transactions").EnumerateArray()))
            {
                var raw = t.GetProperty("raw_data");
                var contract = raw.GetProperty("contract")[0];
                var kind = contract.GetProperty("type").GetString();
                if (kind is not ("TransferContract" or "TriggerSmartContract") || (kind[1] == 'r' && kind[2] == 'a' ? coins : calls) >= 10 || raw.TryGetProperty("data", out _) || contract.TryGetProperty("Permission_id", out _)) continue;
                var v = contract.GetProperty("parameter").GetProperty("value");
                if (v.TryGetProperty("call_token_value", out _) || v.TryGetProperty("token_id", out _)) continue;
                long N(JsonElement e, string name) => e.TryGetProperty(name, out var x) ? x.GetInt64() : 0;
                var trigger = kind == "TriggerSmartContract";
                if (trigger) calls++; else coins++;
                tried++;
                var tx = new TronTransaction([.. Hex(raw.GetProperty("ref_block_bytes").GetString()!), .. Hex(raw.GetProperty("ref_block_hash").GetString()!)], N(raw, "expiration"), N(raw, "timestamp"), Hex(v.GetProperty("owner_address").GetString()!),
                    Hex(v.GetProperty(trigger ? "contract_address" : "to_address").GetString()!), N(v, trigger ? "call_value" : "amount"), trigger ? Hex(v.GetProperty("data").GetString()!) : [], N(raw, "fee_limit"));
                var sig = Hex(t.GetProperty("signature")[0].GetString()!);
                if (sig[64] >= 27) sig[64] -= 27;
                if (Hex(tx.Hash()) == t.GetProperty("txID").GetString() && TronAddress.FromPublic(Secp256k1.Recover(sig, tx.Hash())) == TronAddress.FromBytes(Hex(v.GetProperty("owner_address").GetString()!))) right++;
                if (!trigger) { var i = await AskAsync(http, tron.Networks[0].Server + "/wallet/gettransactioninfobyid", new { value = t.GetProperty("txID").GetString() }); if (N(i, "fee") == 1_100_000) opened++; }
            }
        }
        Check($"Tron: {right} of {tried} real transactions are rebuilt exactly ({coins} payments, {calls} calls, {opened} opened a new address for 1.1 TRX)", coins > 0 && calls > 0 && right == tried);
        var said = await ErrorAsync(() => tron.SendAsync(w, new(Of("trx", "TRX"), "TN3W4H6rK2ce4vX9YnFQHwKENnHjoxb3m9", 1, 0, 0, ""), ""));
        Check($"Tron understands a signed payment: {said}", said.Contains("not exist", StringComparison.OrdinalIgnoreCase) || said.Contains("no OwnerAccount", StringComparison.OrdinalIgnoreCase));
        said = await ErrorAsync(() => tron.SendAsync(w, new(Of("trx", "USDT"), "TN3W4H6rK2ce4vX9YnFQHwKENnHjoxb3m9", 1, 0, 1_000_000, ""), ""));
        Check($"and one of USDT: {said}", said.Contains("not exist", StringComparison.OrdinalIgnoreCase) || said.Contains("no OwnerAccount", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task LiveSolanaAsync(HttpClient http, Vault vault, OpenWallet w)
    {
        var solana = new SolanaService(vault, () => null, http);
        await solana.RefreshAsync(w, default);
        Check($"Solana: a new wallet is empty {w.NetProblems.GetValueOrDefault("sol")}", !w.NetProblems.ContainsKey("sol") && w.Coins["sol"].IsZero && w.Coins[Of("sol", "USDC").Id].IsZero);
        var url = SolanaService.Net.Server;
        async Task<JsonElement> Ask(string method, params object[] args) => (await AskAsync(http, url, new { jsonrpc = "2.0", id = 1, method, @params = args })) is var r && r.TryGetProperty("result", out var x) ? x : r.GetProperty("error");
        var usdc = Of("sol", "USDC").Contract;
        var recent = (await Ask("getSignaturesForAddress", usdc, new { limit = 40 })).EnumerateArray().Select(s => s.GetProperty("signature").GetString()!).ToList();
        int signed = 0, checkedSigs = 0, accounts = 0, tokens = 0;
        List<string> people = ["5tzFkiKscXHK5ZXCGbXZxdw7gTjjD1mBwuoFbhUvuAi9"]; // a wallet of a large exchange, which has both
        foreach (var id in recent)
        {
            var t = await Ask("getTransaction", id, new { encoding = "base64", commitment = "confirmed", maxSupportedTransactionVersion = 0 });
            if (checkedSigs >= 20) break;
            if (t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("transaction", out var raw64)) continue;
            var raw = Convert.FromBase64String(raw64[0].GetString()!);
            int n = raw[0];
            var message = raw[(1 + 64 * n)..];
            var first = message[0] >= 0x80 ? 1 : 0;
            for (int i = 0; i < n; i++)
            {
                checkedSigs++;
                if (Ed25519.Verify(raw.AsSpan(1 + 64 * i, 64), message, message.AsSpan(first + 4 + 32 * i, 32))) signed++;
            }
            // Where real wallets keep their USDC.
            foreach (var b in t.GetProperty("meta").GetProperty("postTokenBalances").EnumerateArray())
            {
                if (b.GetProperty("mint").GetString() != usdc || b.GetProperty("programId").GetString() != MockSol.Tokens) continue;
                var index = b.GetProperty("accountIndex").GetInt32();
                if (index >= message[first + 3]) continue;
                tokens++;
                if (Base58.Encode(SolAddress.TokenAccount(SolAddress.Bytes(b.GetProperty("owner").GetString()!), SolAddress.Bytes(usdc))) == Base58.Encode(message[(first + 4 + 32 * index)..(first + 36 + 32 * index)])) { accounts++; if (b.GetProperty("uiTokenAmount").GetProperty("amount").GetString() != "0") people.Add(b.GetProperty("owner").GetString()!); }
            }
        }
        Check($"Solana: {signed} of {checkedSigs} real signatures are checked exactly", signed > 0 && signed == checkedSigs);
        Check($"Solana: {accounts} of {tokens} USDC accounts are where this code expects them", accounts > 0); // programs keep theirs in other places, and one exact match cannot be luck
        // Payments of somebody who has SOL and USDC, tried by the network without a signature. Nothing is sent.
        var hash = Base58.Decode((await Ask("getLatestBlockhash")).GetProperty("value").GetProperty("blockhash").GetString()!)!;
        var mint = SolAddress.Bytes(usdc);
        var tried = false;
        foreach (var person in people.Distinct())
        {
            var rich = SolAddress.Bytes(person);
            var h = Base58.Encode(SolAddress.TokenAccount(rich, mint));
            if (!Ed25519.IsOnCurve(rich)) continue;
            var own = (await Ask("getAccountInfo", Base58.Encode(rich), new { encoding = "base64" })).GetProperty("value");
            if (own.ValueKind == JsonValueKind.Null || own.GetProperty("owner").GetString() != MockSol.System || own.GetProperty("lamports").GetInt64() < 20_000_000) continue;
            // An account that its token has frozen cannot send.
            var held = (await Ask("getAccountInfo", h, new { encoding = "base64" })).GetProperty("value");
            if (held.ValueKind == JsonValueKind.Null || Convert.FromBase64String(held.GetProperty("data")[0].GetString()!)[108] != 1) continue;
            var them = SolAddress.Bytes(w.SolAddress);
            var account = SolAddress.TokenAccount(them, mint);
            foreach (var (what, steps) in new (string, SolInstruction[])[] { ("SOL", [SolInstruction.WorkLimit(1_000), SolInstruction.WorkPrice(200_000), SolInstruction.Transfer(rich, them, 2_000_000)]), ("USDC with a new account", [SolInstruction.WorkLimit(80_000), SolInstruction.WorkPrice(200_000), SolInstruction.OpenTokenAccount(rich, account, them, mint), SolInstruction.TransferToken(rich, SolAddress.Bytes(h), account, mint, 1, 6)]) })
            {
                byte[] raw = [1, .. new byte[64], .. new SolTransaction(rich, hash, steps).Message()];
                var r = await Ask("simulateTransaction", Convert.ToBase64String(raw), new { encoding = "base64", sigVerify = false, replaceRecentBlockhash = true });
                var good = r.TryGetProperty("value", out var v) && v.GetProperty("err").ValueKind == JsonValueKind.Null;
                Check($"Solana would do a payment of {what} for somebody who has it{(good ? "" : ": " + r)}", good);
            }
            tried = true;
            break;
        }
        Check("somebody was found to try that with", tried);
        // A broken signature must get another answer than a good one.
        using (var keys = vault.Keys(w.Info))
        {
            var (raw, _) = new SolTransaction(SolAddress.Bytes(w.SolAddress), hash, [SolInstruction.Transfer(SolAddress.Bytes(w.SolAddress), mint, 1)]).Sign(keys.AccountKey("sol"));
            async Task<string> Try() => (await Ask("simulateTransaction", Convert.ToBase64String(raw), new { encoding = "base64", sigVerify = true, commitment = "confirmed" })).ToString();
            var good = await Try();
            raw[10] ^= 1;
            var broken = await Try();
            Check($"Solana finds a broken signature: {broken[..Math.Min(150, broken.Length)]}", broken.Contains("signature", StringComparison.OrdinalIgnoreCase) && !good.Contains("signature", StringComparison.OrdinalIgnoreCase));
        }
        // Payments from the empty wallet. The network reads them, checks the signature and refuses because nobody has paid in there yet.
        foreach (var (asset, opens) in new[] { (Of("sol", "SOL"), false), (Of("sol", "USDC"), true) })
        {
            var said = "";
            // Some computers behind the public server refuse without a reason, so ask until one says it.
            for (int i = 0; i < 8 && !said.Contains("failed:") && !said.Contains('['); i++) said = await ErrorAsync(() => solana.SendAsync(w, new(asset, "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM", 1_000_000, 0, opens, 200_000, ""), ""));
            Check($"Solana understands a signed payment of {asset.Symbol}: {said}", said.Contains("no record of a prior credit") || said.Contains("may not be used to pay transaction fees") || said.Contains("InvalidAccountForFee"));
        }
    }
}
