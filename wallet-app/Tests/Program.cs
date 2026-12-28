// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Usage: Bitgem.Wallet.Tests <folder with bitgemd.exe and bitgem-keys.dll> <empty test folder>
// Runs a node of its own on the practice network.
//        ... <folder> evm <empty test folder>   Ethereum type networks, against a small network in memory
//        ... <folder> btc <empty test folder>, live-btc, mock-btc <port>   the same for Bitcoin
//        ... <folder> tronsol <empty test folder>, live-tronsol, mock-tron <port>, mock-sol <port>   the same for Tron and Solana
//        ... <folder> miner <empty test folder> mines for less than a minute, on 16 threads
//        ... <folder> pool <empty test folder> three members mine together for about half a minute
//        ... <folder> pool-validator <empty test folder> the pool of a validator with its fee, about half a minute
//        ... <folder> vps <empty test folder> <server> <user> <file with the password> <folder with bitgem-vps.txt> [folder with another version of it]   the engine on a server, through SSH
//        ... <folder> vpskey <empty test folder> <server> <folder with bitgem-vps.txt> <ssh or a stand-in> <script that plays the provider>   the key that the app makes, and changing it
//        ... <folder> pool-fair <empty test folder> [seconds] fairness with 10 s shares, 300 s unless told
//        ... <folder> explorer <empty test folder> the block explorer's index against the node, also through a reorganization
//        ... <folder> explorer-demo <empty test folder> [seconds] a practice chain with payments, for looking at the explorer
//        ... <folder> live-evm                  the same code against the real networks, reading only
//        ... <folder> mock-evm <port>           the network in memory, for test-wallet-ui.ps1
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Bitgem.Wallet;

// SSH asks this program for the password, as it asks the app.
if (Vps.Askpass()) return 0;
var bin = Path.GetFullPath(args[0]);
var root = Path.GetFullPath(args[1]);
NativeLibrary.SetDllImportResolver(typeof(Mldsa).Assembly, (name, _, _) => name == "bitgem-keys" ? NativeLibrary.Load(Path.Combine(bin, "bitgem-keys.dll")) : 0);
if (args[1] == "mock-evm") { await new MockEvm(int.Parse(args[2]), true).RunAsync(); return 0; }
if (args[1] == "mock-btc") { await new MockBtc(int.Parse(args[2]), true).RunAsync(); return 0; }
if (args[1] == "mock-tron") { await new MockTron(int.Parse(args[2]), true).RunAsync(); return 0; }
if (args[1] == "mock-sol") { await new MockSol(int.Parse(args[2]), true).RunAsync(); return 0; }
if (args[1] == "cpu") return MinerTests.RunCpu(bin, args[2]);
if (args[1] == "live-tronsol") return TronSolTests.Live();
if (args[1] == "tronsol") return TronSolTests.Run(args[2]);
if (args[1] == "live-evm") return EvmTests.Live();
if (args[1] == "live-btc") return BtcTests.Live();
if (args[1] == "evm") return EvmTests.Run(args[2]);
if (args[1] == "btc") return BtcTests.Run(args[2]);
if (args[1] == "miner") return MinerTests.Run(bin, args[2]);
if (args[1] == "vpskey") return VpsTests.RunKeyAsync(args[2], args[3], args[4], args[5], args[6]).GetAwaiter().GetResult();
if (args[1] == "vps") return VpsTests.RunAsync(args[2], args[3], args[4], args[5], args[6], args.ElementAtOrDefault(7) ?? "ssh").GetAwaiter().GetResult();
if (args[1] == "pool") return PoolTests.Run(bin, args[2]);
if (args[1] == "pool-validator") return PoolTests.Validators(bin, args[2]);
if (args[1] == "pool-many") return PoolTests.Many(bin, args[2], args.Length > 3 ? int.Parse(args[3]) : 1800, args.Length > 4 ? int.Parse(args[4]) : 200);
if (args[1] == "pool-phone") return PoolTests.ForPhone(bin, args[2], args[3], int.Parse(args[4]));
if (args[1] == "tickets") return ExplorerTests.Tickets(bin, args[2], args.Length > 3);
if (args[1] == "vaultstake") return ExplorerTests.VaultStake(bin, args[2], args.Length > 3);
if (args[1] == "vaultstart") return ExplorerTests.VaultStart(bin, args[2]);
if (args[1] == "testnet") return await TestnetTests.RunAsync(bin, args[2], args[3], args[4]);
if (args[1] == "bond") return ExplorerTests.Bond(bin, args[2]);
if (args[1] == "vaultbond") return ExplorerTests.Bond(bin, args[2], true);
if (args[1] == "explorer") return ExplorerTests.Run(bin, args[2]);
if (args[1] == "explorer-demo") return ExplorerTests.Demo(bin, args[2], args.Length > 3 ? int.Parse(args[3]) : 600);
if (args[1] == "pool-fair") return PoolTests.Fair(bin, args[2], args.Length > 3 ? int.Parse(args[3]) : 300);
if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
var clock = Stopwatch.StartNew();
int failed = 0;
var net = Network.Local;
void Check(string name, bool ok) { if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {clock.Elapsed.TotalSeconds,5:0.0} s  {name}"); }
string Error(Action a) { try { a(); return ""; } catch (WalletException e) { return e.Message; } }
static async Task<string> RefusedAsync(Func<Task> act) { try { await act(); return ""; } catch (RpcException e) { return e.Message; } }
async Task<string> ErrorAsync(Func<Task> a) { try { await a(); return ""; } catch (WalletException e) { return e.Message; } }

// Official BIP 39 test vectors for 256 bits.
Check("24 words of zeros", string.Join(' ', RecoveryWords.FromEntropy(new byte[32])) == string.Concat(Enumerable.Repeat("abandon ", 23)) + "art");
Check("24 words of ones", string.Join(' ', RecoveryWords.FromEntropy(Enumerable.Repeat((byte)255, 32).ToArray())) == string.Concat(Enumerable.Repeat("zoo ", 23)) + "vote");
var vector = "hamster diagram private dutch cause delay private meat slide toddler razor book happy fancy gospel tennis maple dilemma loan word shrug inflict delay length";
Check("official example words", Convert.ToHexStringLower(RecoveryWords.ToEntropy(vector)) == "68a79eaca2324873eacc50cb9c6eca8cc68ea5d936f98787c60c7ebc74e6ce7c");
for (int i = 0; i < 200; i++) { var e = RandomNumberGenerator.GetBytes(32); if (!RecoveryWords.ToEntropy(string.Join("  ", RecoveryWords.FromEntropy(e)).ToUpper()).SequenceEqual(e)) { Check("random words", false); break; } }
Check("a swapped word is found", Error(() => RecoveryWords.ToEntropy(vector.Replace("hamster diagram", "diagram hamster"))).Contains("belong together"));
Check("a misspelled word is named", Error(() => RecoveryWords.ToEntropy(vector.Replace("dutch", "duch"))).Contains("Word 4"));
Check("missing words are counted", Error(() => RecoveryWords.ToEntropy("river orbit")).Contains("2 now"));
var twelve = "legal winner thank year wave sausage worth useful legal winner thank yellow";
Check("official example with 12 words", Convert.ToHexStringLower(RecoveryWords.ToEntropy(twelve)) == string.Concat(Enumerable.Repeat("7f", 16)) && string.Join(' ', RecoveryWords.FromEntropy(RecoveryWords.ToEntropy(twelve))) == twelve);
Check("12 words of zeros", string.Join(' ', RecoveryWords.FromEntropy(new byte[16])) == string.Concat(Enumerable.Repeat("abandon ", 11)) + "about");
Check("a wrong last word of 12 is found", Error(() => RecoveryWords.ToEntropy(twelve.Replace("yellow", "zoo"))).Contains("belong together"));
Check("13 words are refused", Error(() => RecoveryWords.ToEntropy(twelve + " zoo")).Contains("13 now"));
{
    // Launch day: the wallets of the test network come along to the main network.
    var place = Directory.CreateTempSubdirectory("bitgem-bring-").FullName;
    string from = Path.Combine(place, "test.dat"), to = Path.Combine(place, "main.dat");
    var kept = RandomNumberGenerator.GetBytes(32);
    using (var v = Vault.Create(from, "a long password 1")) v.Add("Savings", "#2E9E6B", kept, false);
    var same = File.ReadAllBytes(from);
    Check("a wrong password brings no wallets to the main network", Error(() => Vault.Bring(to, from, "another password 2")).Contains("not correct") && !File.Exists(to));
    using (var v = Vault.Bring(to, from, "a long password 1")) Check("the wallets come along to the main network", v.Wallets.Count == 1 && v.Wallets[0].Name == "Savings" && v.Entropy(v.Wallets[0]).AsSpan().SequenceEqual(kept));
    using (var v = Vault.Open(to, "a long password 1")) Check("they are still there after closing the app, and the old file did not change", v.Wallets.Count == 1 && File.ReadAllBytes(from).AsSpan().SequenceEqual(same));
    Directory.Delete(place, true);
    Check("before the launch every app starts on the test network", Network.Launched || Network.FromArgs(["--network", "main"]) == Network.Test && Network.FromArgs([]) == Network.Test && Network.FromArgs(["--network", "practice"]) == Network.Local);
}
Check("a private key can be written and read", PrivateKey.Parse(" " + PrivateKey.Format(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()).ToUpper() + "\n")[31] == 31);
Check("bad private keys are refused", Error(() => PrivateKey.Parse("abc")).Contains("3 now") && Error(() => PrivateKey.Parse(new string('g', 64))).Contains("\"g\"") && Error(() => PrivateKey.Parse("5HueCGU8rMjxEXxiPuD5BDku4MkFqeZyd4dZ1jvhTVqvbTLvyTJ")).Contains("Bitcoin"));
using (var k = new KeyTree(new byte[16]))
{
    // Pinned for the same reason.
    Console.WriteLine($"             {k.Address(0, 0, Network.Main)}");
    Check("the derivation from 12 words never changes", k.Address(0, 0, Network.Main) == "gem1zrv44tstzndgjst0390nz7m6yyhj8j62jpqftaclfk3nda0lsqzysypwvka");
    // Made by OpenSSL and Node.js, not by this code.
    Check("the vault from 12 words never changes", k.VaultAddress(0, Network.Main) == "gem2zztrdwy2pzcjwn0ekx36r6na6srt5a4pyqrp3lywqe9d9afuk8v0slwh03x");
    using var one = new KeyTree(k.Seed(0, 0), true);
    Check("a private key gives the same address as its wallet", one.Address(0, 0, Network.Main) == k.Address(0, 0, Network.Main));
}
using (var k = new KeyTree(new byte[32]))
{
    // Pinned: if this changes, nobody can restore an existing wallet.
    var a = k.Address(0, 0, Network.Main);
    Console.WriteLine($"             {a}");
    Check("the key derivation never changes", a == "gem1zr2nxs8wah858s7epm5xdtsf0tm465ugdrns89pmvzldv04907xvs4d7juj");
    var v = k.VaultAddress(0, Network.Main);
    Console.WriteLine($"             {v}");
    Check("the vault from 24 words never changes", v == "gem2z8q2v3gcgvm7j7n3eesywfg8xtjlm9a7pzg5s86360qfke2l7sq7swy30hk");
    Check("a vault has keys of its own", !k.VaultSeed(0).AsSpan(0, 32).SequenceEqual(k.Seed(0, 0)) && !k.VaultSeed(0).AsSpan().SequenceEqual(k.VaultSeed(1)) && k.VaultSeed(0).Length == 80);
    Check("the main network takes no vault before its block", Error(() => Bech32m.Read(v, Network.Main)).Contains("from block 1,500"));
    var pv = k.VaultAddress(0, net);
    Check("a vault address can be read, and is not an everyday one", Bech32m.Read(pv.ToUpperInvariant(), net) is { Vault: true, Hash.Length: 32 } && Error(() => Bech32m.Decode(pv, net)).Contains("vault address cannot be used here") && !Bech32m.Read(k.Address(0, 0, net), net).Vault);
    Check("typing mistakes in a vault address are found", Enumerable.Range(0, pv.Length).All(i => Error(() => Bech32m.Read(pv[..i] + (pv[i] == 'q' ? 'p' : 'q') + pv[(i + 1)..], net)) != "") && Error(() => Bech32m.Read(pv.Replace("gemrt2z", "gemrt1z"), net)).Contains("typing mistake") && Error(() => Bech32m.Read(k.Address(0, 0, net).Replace("gemrt1z", "gemrt2z"), net)).Contains("typing mistake"));
    Check("keys differ by chain, number and account", new[] { k.Seed(0, 0), k.Seed(1, 0), k.Seed(0, 1), k.Seed(0, 0, 1) }.Select(Convert.ToHexString).Distinct().Count() == 4);
    Check("typing mistakes in an address are found", Error(() => Bech32m.Decode(a[..20] + (a[20] == 'q' ? 'p' : 'q') + a[21..], Network.Main)).Contains("typing mistake"));
    Check("addresses of another network are refused", Error(() => Bech32m.Decode(a, net)).Contains("another Bitgem network"));
    Check("Bitcoin addresses are refused", Error(() => Bech32m.Decode("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Network.Main)).Contains("not a Bitgem address"));
    Check("capital letters from a QR code work", Bech32m.Decode(a.ToUpperInvariant(), Network.Main).Length == 32);
}
Check("amounts", Amount.Parse("0.00000001") == 1 && Amount.Parse("44000000") == Amount.Max && Amount.Format(128453257371) == "1,284.53257371" && Amount.Short(199999999) == "1.99");
Check("bad amounts are refused", new[] { "", "0", "-1", "1,5", "1.123456789", "44000001", "abc", "1e3" }.All(t => Error(() => Amount.Parse(t)) != ""));

Directory.CreateDirectory(root);
var file = Path.Combine(root, "wallets.dat");
var vault = Vault.Create(file, "first password");
Check("a short password is refused", Error(() => Vault.CheckNew("short")) != "");
var secret = RandomNumberGenerator.GetBytes(32);
var main = vault.Add("Main wallet", "emerald", secret, false);
var savings = vault.Add("Savings", "sapphire", RandomNumberGenerator.GetBytes(32), false);
Check("the same words cannot be added twice", Error(() => vault.Add("Copy", "ruby", secret, true)).Contains("Main wallet"));
var text = File.ReadAllText(file);
Check("nothing readable in the file", !text.Contains("Main") && !text.Contains(Convert.ToBase64String(secret)[..12]));
Check("a wrong password is refused", Error(() => Vault.Open(file, "wrong password")).Contains("not correct"));
vault.ChangePassword("first password", "second password");
Check("the old password stops working", Error(() => Vault.Open(file, "first password")).Contains("not correct"));
vault.Dispose();
vault = Vault.Open(file, "second password");
(main, savings) = (vault.Wallets[0], vault.Wallets[1]);
Check("the words survive a new password", vault.Entropy(main).SequenceEqual(secret) && vault.Wallets.Count == 2);
var bytes = File.ReadAllBytes(file);
bytes[^20] ^= 1;
File.WriteAllBytes(file + ".bad", bytes);
Check("a changed file is refused", Error(() => Vault.Open(file + ".bad", "second password")) != "");

var node = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
try
{
    await node.StartAsync(false);
    Check("the node starts", true);
    var key = await node.CallAsync("createmldsakey");
    var made = Bech32m.Encode(net.Hrp, SHA256.HashData(Mldsa.PublicKey(Convert.FromHexString(key.GetProperty("seed").GetString()!))));
    Check("the app and the node make the same address", made == key.GetProperty("address").GetString());
    Check("the descriptor checksum is right", (await node.CallAsync("getdescriptorinfo", $"addr({made})")).GetProperty("descriptor").GetString() == WalletService.Descriptor(made));

    var s = new WalletService(vault, node, net);
    var t0 = clock.Elapsed;
    var (a, b) = (s.Open(main), s.Open(savings));
    Console.WriteLine($"             400 addresses in {(clock.Elapsed - t0).TotalMilliseconds:0} ms");
    await s.RefreshAsync();
    if (a.Problem is not null) Console.WriteLine("problem: " + a.Problem);
    Check("wallets start empty", a.Problem is null && a.Available == 0 && a.Activity.Count == 0 && !a.Searching);
    Check("an empty wallet cannot send", (await ErrorAsync(() => s.PlanAsync(a, b.ReceiveAddress, Amount.Coin))).Contains("nothing to send"));
    var first = a.ReceiveAddress;
    await s.MineAsync(103, first);
    await s.RefreshAsync();
    Check($"mined coins arrive: {Amount.Format(a.Available)} ready, {Amount.Format(a.Maturing)} maturing", a.Available == 21759736244 && a.Maturing > 0 && a.Activity[0] is { Kind: ActivityKind.Mined, Maturing: true });
    Check("a used address is replaced by a new one", a.ReceiveAddress != first);

    var p = await s.PlanAsync(a, b.ReceiveAddress, 100 * Amount.Coin);
    Check($"two coins are combined, fee {Amount.Format(p.Fee)}", p.Inputs.Count == 2 && p.Outputs.Count == 2 && p.Inputs.Sum(i => i.Value) - p.Outputs.Sum(o => o.Value) == p.Fee);
    var id = await s.SendAsync(a, p, " Rent ");
    var sent = await node.CallAsync("getmempoolentry", id);
    Check("the size for the fee is exact", sent.GetProperty("vsize").GetInt64() == Transaction.VirtualSize(2, 2));
    Check("sending the same payment again does not pay twice", await s.SendAsync(a, p, "") == id);
    var twice = p with { Outputs = [new(p.Outputs.Sum(o => o.Value), RandomNumberGenerator.GetBytes(32))] };
    Check("the same coins cannot be sent to somebody else", (await ErrorAsync(() => s.SendAsync(a, twice, ""))).Contains("did not accept"));
    await s.RefreshAsync();
    Check("the payment is on its way", b.Pending == 100 * Amount.Coin && b.Available == 0 && b.Activity[0].Confirmations == 0);
    Check("change is not shown as income", a.Activity[0] is { Kind: ActivityKind.Sent, OtherWallet: "Savings" } x && x.Value == 100 * Amount.Coin && x.Fee == p.Fee && a.Activity.Count(y => y.TxId == id) == 1);
    Check("the balance is right to the last digit", a.Available == 21759736244 - 100 * Amount.Coin - p.Fee);
    Check("the note is kept", main.Notes[id] == "Rent");
    await s.ConfirmWaitingAsync();
    await s.RefreshAsync();
    Check("the payment is confirmed", b.Available == 100 * Amount.Coin && b.Pending == 0);

    // A chosen fee, then the same payment again with a higher one (Speed up).
    var (rates, quiet) = await s.RatesAsync();
    Check($"a quiet network has fixed fees {rates.Slow}/{rates.Normal}/{rates.Fast}", quiet && rates.Normal == 10 && rates.Slow <= rates.Normal && rates.Fast > rates.Normal);
    Check("a fee under 0.1 ors/vB is refused", (await ErrorAsync(() => s.PlanAsync(a, b.ReceiveAddress, Amount.Coin, 0.05))).Contains("at least"));
    var stranger = Bech32m.Encode(net.Hrp, RandomNumberGenerator.GetBytes(32));
    var slow = await s.PlanAsync(a, stranger, 3 * Amount.Coin, 1);
    Check("the chosen fee is paid", slow.Fee == Transaction.VirtualSize(slow.Inputs.Count, slow.Outputs.Count));
    var slowId = await s.SendAsync(a, slow, "Slow one");
    var waiting = await s.WaitingAsync(a, slowId);
    Check($"a waiting payment can be sped up, now {waiting?.Rate:0.##} ors/vB", waiting is { Value: 300000000 } && waiting.Fee == slow.Fee && Math.Abs(waiting.Rate - 1) < 0.01);
    Check("a lower fee is refused for a speed up", (await ErrorAsync(() => s.PlanSpeedUpAsync(waiting!, 1))).Contains("higher than now"));
    var fast = await s.PlanSpeedUpAsync(waiting!, 18);
    var fastId = await s.SpeedUpAsync(a, waiting!, fast);
    var pool = (await node.CallAsync("getrawmempool")).EnumerateArray().Select(x => x.GetString()).ToList();
    Check("the faster payment replaced the first one", pool.Contains(fastId) && !pool.Contains(slowId) && fast.Fee == (long)Math.Ceiling(Transaction.VirtualSize(fast.Inputs.Count, 2) * 18.0));
    await s.RefreshAsync();
    Check("only the faster one is shown, with the note", a.Activity.Count(x => x.TxId == slowId) == 0 && a.Activity.Count(x => x.TxId == fastId) == 1 && main.Notes[fastId] == "Slow one" && await s.WaitingAsync(a, slowId) is null);
    await s.ConfirmWaitingAsync();
    await s.RefreshAsync();
    Check("the faster payment is paid once", a.Activity.First(x => x.TxId == fastId).Confirmations == 1 && a.Activity.Count(x => x.TxId == slowId) == 0);

    // Contracts: the account of the first address, GEM in, a new contract, GEM out.
    var cs = new ContractService(node, vault, net);
    var account = cs.Account(a);
    Check("the contract account is the start of the first key hash", account == ContractService.AccountOf(Bech32m.Decode(first, net)) && ContractService.IsAccount(account));
    var moveIn = await cs.PlanAsync(a, CallKind.MoveIn, "", [], 2 * Amount.Coin, 1);
    var moveId = await cs.SendAsync(a, moveIn, "Move in 2 GEM");
    var inPool = await node.CallAsync("getmempoolentry", moveId);
    Check($"a move in is signed and sent, {moveIn.GasLimit} gas at most", inPool.GetProperty("vsize").GetInt64() == Transaction.VirtualSize(moveIn.Inputs.Count, 2, Transaction.CallItem(moveIn.GasLimit, 1, 0, []).Length) && moveIn.Inputs[0].KeyHash.SequenceEqual(Bech32m.Decode(first, net)));
    Check("the fee covers the size and the gas", Amount.FromGem(inPool.GetProperty("fees").GetProperty("base").GetDecimal()) == moveIn.Fee);
    Check("its call waits for a block", (await cs.StateAsync(main.Calls[0])).Status == "waiting");
    await s.ConfirmWaitingAsync();
    var moved = await cs.StateAsync(main.Calls[0]);
    var (inAccount, _, _, _) = await cs.AccountAsync(account);
    Check($"the GEM are in the account: {Amount.Format(inAccount)}", moved is { InBlock: true, Status: "success" } && inAccount == 2 * Amount.Coin - 1_000_000 + (moveIn.GasLimit - moved.GasUsed));
    var newContract = await cs.PlanAsync(a, CallKind.Call, "", Convert.FromHexString("6007600c60003960076000f3" + "60003560005500"), 0, 1);
    Check("making a contract is tried first", newContract.Tried.Created is { } && newContract.Tried.Works);
    await cs.SendAsync(a, newContract, "New contract");
    await s.ConfirmWaitingAsync();
    var madeState = await cs.StateAsync(main.Calls[0]);
    Check($"the contract is made: {madeState.Created}", madeState.Created == newContract.Tried.Created && (await cs.AccountAsync(madeState.Created!)).CodeSize == 7);
    Check("a call that fails is refused before sending", (await ErrorAsync(() => cs.PlanAsync(a, CallKind.MoveOut, "", [], 50 * Amount.Coin, 1)))is var tooMuch && (tooMuch.Contains("Move GEM in first") || tooMuch.Contains("would fail")));
    var outPlan = await cs.PlanAsync(a, CallKind.MoveOut, "", [], Amount.Coin / 2, 1);
    await cs.SendAsync(a, outPlan, "Move out 0.5 GEM");
    await s.ConfirmWaitingAsync();
    await s.RefreshAsync();
    var outState = await cs.StateAsync(main.Calls[0]);
    var settled = (await node.CallAsync("listunspent", main.Id, default, 1, 9999, new[] { first })).EnumerateArray().Any(c => Amount.FromGem(c.GetProperty("amount").GetDecimal()) == Amount.Coin / 2);
    Check("a move out comes back as a coin of the first address", outState.Status == "success" && settled);
    Check("the wallet keeps its calls", main.Calls.Count == 3 && main.Calls[2].Text == "Move in 2 GEM");

    Check("too much is refused, with the fee", (await ErrorAsync(() => s.PlanAsync(b, first, 100 * Amount.Coin))).Contains("Not enough GEM"));
    var all = await s.PlanAsync(b, a.ReceiveAddress, null);
    await s.SendAsync(b, all, "");
    await s.ConfirmWaitingAsync();
    await s.RefreshAsync();
    Check("sending everything leaves zero", b.Available == 0 && b.Pending == 0 && all.Total == 100 * Amount.Coin);
    Check("a wallet without a coin on its first address is told so", (await ErrorAsync(() => cs.PlanAsync(b, CallKind.MoveIn, "", [], Amount.Coin, 1))).Contains("first address"));

    // Another computer that only has the 24 words. Skip many addresses first.
    for (int i = 0; i < 49; i++) s.NextAddress(b);
    Check("unused addresses are limited", Error(() => { for (int i = 0; i < 5; i++) s.NextAddress(b); }) != "");
    await s.SendAsync(a, await s.PlanAsync(a, b.ReceiveAddress, 7 * Amount.Coin), "");
    await s.ConfirmWaitingAsync();
    await s.RefreshAsync();
    var far = b.Info.NextReceive;
    using var other = Vault.Create(Path.Combine(root, "other.dat"), "third password");
    var s2 = new WalletService(other, node, net);
    var ra = s2.Open(other.Add("Restored", "ruby", RecoveryWords.ToEntropy(string.Join(' ', RecoveryWords.FromEntropy(secret))), true));
    var rb = s2.Open(other.Add("Restored 2", "ruby", vault.Entropy(savings), true));
    for (int i = 0; i < 50 && (ra.Searching || rb.Searching); i++) await s2.RefreshAsync();
    var early = (ra.Available, ra.Searching, ra.Ready);
    // The search can end just after a refresh that did not wait for it any more: read once more, as the app does every few seconds.
    await s2.RefreshAsync();
    if (early.Available != ra.Available) Console.WriteLine($"             before the last refresh: {early}");
    Check($"24 words bring back everything: {Amount.Format(ra.Available)}", ra.Available == a.Available && ra.Maturing == a.Maturing && ra.Activity.Count == a.Activity.Count && rb.Available == 7 * Amount.Coin);
    Check("a restored wallet does not reuse addresses", rb.Info.NextReceive == far && ra.Info.NextChange == a.Info.NextChange);
    await s2.SendAsync(ra, await s2.PlanAsync(ra, rb.ReceiveAddress, Amount.Coin), "");
    Check("a restored wallet can send", true);

    // A private key: coins come in, change returns to the same address, and the key alone is the whole wallet.
    Check("the key of a wallet that is already here is refused", Error(() => s2.Import("Key", "amber", PrivateKey.Parse(s2.PrivateKeyOf(ra, ra.ReceiveAddress)))).Contains("Restored"));
    var key1 = RandomNumberGenerator.GetBytes(32);
    var k1 = s2.Import("Key", "amber", key1);
    Check("the same key is refused twice", Error(() => s2.Import("Key 2", "amber", key1)).Contains("\"Key\""));
    await s2.SendAsync(ra, await s2.PlanAsync(ra, k1.ReceiveAddress, 5 * Amount.Coin), "");
    await s2.ConfirmWaitingAsync();
    for (int i = 0; i < 50 && k1.Available == 0; i++) await s2.RefreshAsync();
    var home = k1.ReceiveAddress;
    Check("an imported key receives coins", k1.Available == 5 * Amount.Coin && k1.Activity.Count == 1);
    Check("it cannot send to itself", (await ErrorAsync(() => s2.PlanAsync(k1, home, Amount.Coin))).Contains("same wallet"));
    var kp = await s2.PlanAsync(k1, rb.ReceiveAddress, 2 * Amount.Coin);
    await s2.SendAsync(k1, kp, "");
    await s2.ConfirmWaitingAsync();
    await s2.RefreshAsync();
    Check("the change returns to the same address", k1.Available == 3 * Amount.Coin - kp.Fee && k1.ReceiveAddress == home && k1.Problem is null);
    Check("the change is not shown as income", k1.Activity.Count == 2 && k1.Activity[0] is { Kind: ActivityKind.Sent } ks && ks.Value == 2 * Amount.Coin && ks.Fee == kp.Fee);
    Check("it always keeps one address", Error(() => s2.NextAddress(k1)).Contains("same address") && s2.PrivateKeyOf(k1, home) == PrivateKey.Format(key1));
    var list = await s2.AddressesAsync(ra);
    Check("the addresses hold the whole balance", list.Sum(x => x.Value) == ra.Available + ra.Maturing && list[0].Value >= list[1].Value && list.Any(x => x.Address == ra.ReceiveAddress));
    // The key of the address with the most coins, taken to another computer.
    using var third = Vault.Create(Path.Combine(root, "third.dat"), "fourth password");
    var s4 = new WalletService(third, node, net);
    var k2 = s4.Import("Exported", "ruby", PrivateKey.Parse(s2.PrivateKeyOf(ra, list[0].Address)));
    for (int i = 0; i < 50 && k2.Searching; i++) await s4.RefreshAsync();
    Check("an exported key brings the coins of its address", k2.Available + k2.Maturing == list[0].Value && k2.ReceiveAddress == list[0].Address);
    var w12 = s4.Open(third.Add("Twelve", "ruby", RandomNumberGenerator.GetBytes(16), false));
    Check("the kind of wallet is known", w12.Info.WordCount == 12 && k2.Info.WordCount == 0 && main.WordCount == 24);
    third.ChangePassword("fourth password", "fifth password");
    using (var reread = Vault.Open(Path.Combine(root, "third.dat"), "fifth password"))
        Check("keys and 12 words survive a new password", reread.Wallets[0].SingleKey && reread.Keys(reread.Wallets[0]).Address(0, 0, net) == k2.ReceiveAddress && reread.Keys(reread.Wallets[1]).Address(0, 0, net) == w12.ReceiveAddress);

    await node.StopAsync();
    var again = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
    await again.StartAsync(false);
    // As if the app was killed: a new start takes over from the node that still runs.
    node = new Node(Path.Combine(bin, "bitgemd" + Exe), Path.Combine(root, "node"), net);
    await node.StartAsync(false);
    var s3 = new WalletService(vault, node, net);
    var c = s3.Open(main);
    await s3.RefreshAsync();
    Check("everything is still there after a restart", c.Problem is null && c.Activity.Count == a.Activity.Count + 2);

    // Accounts: each address with its own balance, and payments from one of them only.
    var acc = s3.Open(vault.Add("Accounts", "ruby", RandomNumberGenerator.GetBytes(32), false));
    await s3.RefreshAsync();
    var a1 = acc.Accounts.Single();
    Check("a new wallet has one account, its first address", a1.Name == "Account 1" && a1.Address == acc.ReceiveAddress && a1.Total == 0);
    var a2 = s3.NewAccount(acc, "Savings");
    var a3 = s3.NewAccount(acc, "");
    Check("new accounts have an address and a name", a2.Name == "Savings" && a3.Name == "Account 3" && new[] { a1.Address, a2.Address, a3.Address }.Distinct().Count() == 3 && acc.Accounts.Count == 3);
    Check("a name is used once and has a limit", Error(() => s3.NewAccount(acc, " savings ")).Contains("already") && Error(() => s3.RenameAccount(acc, a3.Address, "Savings")).Contains("already") && Error(() => s3.RenameAccount(acc, a3.Address, " ")) != "" && Error(() => s3.NewAccount(acc, new string('x', 25))).Contains("24"));
    s3.RenameAccount(acc, a3.Address, "Daily");
    Task Pay(OpenWallet from, string to, long gem) => PayOut(from, to, gem * Amount.Coin);
    async Task PayOut(OpenWallet from, string to, long? value, string? account = null) { await s3.SendAsync(from, await s3.PlanAsync(from, to, value, from: account), ""); await s3.ConfirmWaitingAsync(); await s3.RefreshAsync(); }
    long On(string address) => acc.Accounts.FirstOrDefault(x => x.Address == address)?.Available ?? 0;
    await Pay(c, a1.Address, 10);
    await Pay(c, a2.Address, 20);
    await Pay(c, a2.Address, 5);
    await s3.SendAsync(c, await s3.PlanAsync(c, a3.Address, Amount.Coin), "");
    await s3.RefreshAsync();
    Check("a payment that waits is on its account", acc.Accounts.Single(x => x.Address == a3.Address) is { Name: "Daily", Available: 0, Pending: 100000000 });
    await s3.ConfirmWaitingAsync();
    await s3.RefreshAsync();
    Check("every account has its own balance", On(a1.Address) == 10 * Amount.Coin && On(a2.Address) == 25 * Amount.Coin && On(a3.Address) == Amount.Coin && acc.Accounts.Sum(x => x.Available) == acc.Available);

    var income = acc.Activity.Count;
    var out1 = await s3.PlanAsync(acc, stranger, 3 * Amount.Coin, from: a1.Address);
    Check("only coins of the chosen account pay", out1.Inputs.All(i => i.KeyHash.AsSpan().SequenceEqual(Bech32m.Decode(a1.Address, net))) && out1.Outputs.Count == 2);
    var outId = await s3.SendAsync(acc, out1, "");
    var speed = await s3.WaitingAsync(acc, outId);
    Check("it can be sped up", speed is { Value: 300000000, Change: not null } && speed.Fee == out1.Fee);
    await s3.ConfirmWaitingAsync();
    await s3.RefreshAsync();
    Check("the rest stays on that account, the others do not change", On(a1.Address) == 7 * Amount.Coin - out1.Fee && On(a2.Address) == 25 * Amount.Coin && On(a3.Address) == Amount.Coin && acc.Accounts.Count == 3);
    Check("the rest is not shown as income", acc.Activity.Count == income + 1 && acc.Activity[0] is { Kind: ActivityKind.Sent, Value: 300000000 });
    Check("an account cannot send more than it has", (await ErrorAsync(() => s3.PlanAsync(acc, stranger, 8 * Amount.Coin, from: a1.Address))).Contains("in Account 1") && (await s3.PlanAsync(acc, stranger, 8 * Amount.Coin)).Inputs.Count > 0);
    Check("an account does not pay itself", (await ErrorAsync(() => s3.PlanAsync(acc, a1.Address, Amount.Coin, from: a1.Address))).Contains("address that pays"));

    var between = acc.Activity.Count;
    await PayOut(acc, a3.Address, 2 * Amount.Coin, a2.Address);
    Check("GEM move between accounts", On(a3.Address) == 3 * Amount.Coin && On(a2.Address) < 23 * Amount.Coin && On(a2.Address) > 22 * Amount.Coin);
    Check("a move is shown once out and once in, without the rest", acc.Activity.Count == between + 2 && acc.Activity.Take(2).All(x => x.Address == a3.Address && x.Value == 2 * Amount.Coin) && acc.Activity.Take(2).Single(x => x.Kind == ActivityKind.Sent).OtherWallet == "Daily");
    var emptied = await s3.PlanAsync(acc, stranger, null, from: a2.Address);
    await s3.SendAsync(acc, emptied, "");
    await s3.ConfirmWaitingAsync();
    await s3.RefreshAsync();
    Check("Max empties one account only", On(a2.Address) == 0 && On(a1.Address) == 7 * Amount.Coin - out1.Fee && On(a3.Address) == 3 * Amount.Coin && acc.Accounts.Any(x => x.Name == "Savings"));
    Check("an empty account says so", (await ErrorAsync(() => s3.PlanAsync(acc, stranger, Amount.Coin, from: a2.Address))).Contains("nothing to send in Savings"));

    // Coins on an address of chain 1, as older versions and the phone app put their change.
    string second;
    using (var k = vault.Keys(acc.Info)) second = k.Address(1, 0, net);
    var beforeSecond = acc.Activity.Count;
    await Pay(c, second, 4);
    Check("older change addresses are accounts too, and a payment to one is shown", acc.Accounts.Single(x => x.Address == second) is { Name: "Account 4", Available: 400000000 } && acc.Activity.Count == beforeSecond + 1);
    await PayOut(acc, stranger, Amount.Coin, second);
    Check("they pay and keep the rest", On(second) > 2 * Amount.Coin && acc.Activity.Count == beforeSecond + 2);
    // What each account got and lost adds up to its balance.
    async Task<long> Sum(string? of) => (await s3.ChangesAsync(acc, of)).Sum(x => x.Value);
    var sums = true;
    foreach (var one in acc.Accounts) sums &= await Sum(one.Address) == one.Total;
    Check("the changes of every account add up to its balance", sums && await Sum(null) == acc.Total);
    var ofSecond = await s3.ActivityOfAsync(acc, second);
    Check("an account has its own activity", ofSecond.Count == 2 && ofSecond[0].Kind == ActivityKind.Sent && ofSecond[1].Kind == ActivityKind.Received && (await s3.ActivityOfAsync(acc, a3.Address)).All(x => x.Kind == ActivityKind.Received));
    var together = acc.Available;
    var gather = await s3.PlanAsync(acc, a1.Address, null);
    await s3.SendAsync(acc, gather, "");
    await s3.ConfirmWaitingAsync();
    await s3.RefreshAsync();
    Check("all accounts can be gathered on one", On(a1.Address) == together - gather.Fee && acc.Available == On(a1.Address) && acc.Activity[0].Value == gather.Value);
    Check("an empty account without a name of its own is not shown", acc.Accounts.All(x => x.Address != second) && acc.Accounts.Count == 3);

    // Mined coins wait on their account.
    await s3.MineAsync(1, a3.Address);
    await s3.RefreshAsync();
    Check("mined coins wait on their account", acc.Accounts.Single(x => x.Address == a3.Address) is { Available: 0, Maturing: > 0 } && acc.Maturing == acc.Accounts.Sum(x => x.Maturing));
    using (var reread = Vault.Open(file, "second password"))
        Check("the accounts are in the file", reread.Wallets[^1].Accounts.Where(x => x.Kept).Select(x => x.Name).SequenceEqual(["Savings", "Daily"]));
    // The words alone, on another computer: all accounts with coins are there.
    using var fifth = Vault.Create(Path.Combine(root, "fifth.dat"), "sixth password");
    var s5 = new WalletService(fifth, node, net);
    var racc = s5.Open(fifth.Add("Back", "ruby", vault.Entropy(acc.Info), true));
    for (int i = 0; i < 50 && racc.Searching; i++) await s5.RefreshAsync();
    await s5.RefreshAsync();
    Check("the words bring the accounts with coins back", racc.Problem is null && racc.Accounts.Where(x => x.Total > 0).Select(x => (x.Address, x.Total)).Order().SequenceEqual(acc.Accounts.Where(x => x.Total > 0).Select(x => (x.Address, x.Total)).Order()) && racc.Activity.Count == acc.Activity.Count);

    // The vault: an account whose payments need two signatures, see docs/VAULT.md.
    var owner = s3.Open(vault.Add("With a vault", "ruby", RandomNumberGenerator.GetBytes(32), false));
    await s3.RefreshAsync();
    Check("a wallet does not show a vault that nobody asked for", s3.CanAddVault(owner) && owner.Accounts.Single() is { Vault: false });
    var box = s3.AddVault(owner, "");
    Check("a vault has an address that starts with gemrt2z", box is { Name: "Vault", Vault: true } && box.Address.StartsWith("gemrt2z") && !s3.CanAddVault(owner) && Error(() => s3.AddVault(owner, "")) != "");
    long Has(string address) => owner.Accounts.FirstOrDefault(x => x.Address == address)?.Available ?? 0;
    async Task Block() { await s3.ConfirmWaitingAsync(); await s3.RefreshAsync(); }
    var daily = owner.FirstAddress;
    await s3.SendAsync(c, await s3.PlanAsync(c, daily, 20 * Amount.Coin), "");
    await Block();
    await s3.SendAsync(owner, await s3.PlanAsync(owner, box.Address, 15 * Amount.Coin, from: daily), "");
    await Block();
    Check("an everyday account pays the own vault", Has(box.Address) == 15 * Amount.Coin && owner.Available - owner.Together == 15 * Amount.Coin && owner.Problem is null);
    Check("the vault stays closed for a payment from all accounts", (await ErrorAsync(() => s3.PlanAsync(owner, stranger, 10 * Amount.Coin))).Contains("Not enough GEM") && (await s3.PlanAsync(owner, stranger, null)).Inputs.All(x => !x.Vault));
    var open = await s3.PlanAsync(owner, daily, 5 * Amount.Coin, 2.5, from: box.Address);
    var openId = await s3.SendAsync(owner, open, "from the vault");
    var openEntry = await node.CallAsync("getmempoolentry", openId);
    Check($"the vault pays an everyday account, {openEntry.GetProperty("vsize").GetInt64()} vbytes as planned", openEntry.GetProperty("vsize").GetInt64() == Transaction.VirtualSize(open.Inputs, open.Outputs.Count) && open.Inputs.All(x => x.Vault));
    await s3.RefreshAsync();
    var slowly = await s3.WaitingAsync(owner, openId);
    Check("a payment from the vault can be sped up", slowly is { Value: 500000000, Change.Vault: true } && slowly.Fee == open.Fee);
    var faster = await s3.PlanSpeedUpAsync(slowly!, 8);
    var fasterId = await s3.SpeedUpAsync(owner, slowly!, faster);
    await Block();
    Check("the faster one is in a block, and the rest went back to the vault", Has(box.Address) == 10 * Amount.Coin - faster.Fee && (await node.CallAsync("gettransaction", owner.Info.Id, default, fasterId, true)).GetProperty("confirmations").GetInt32() == 1);
    Check("its note and one line each way are shown", owner.Info.Notes[fasterId] == "from the vault" && owner.Activity.Take(2).All(x => x.TxId == fasterId && x.Value == 5 * Amount.Coin && x.Address == daily));
    // Another wallet's vault, and back.
    var friend = s3.Open(vault.Add("Friend", "ruby", RandomNumberGenerator.GetBytes(32), false));
    await s3.RefreshAsync();
    await s3.SendAsync(owner, await s3.PlanAsync(owner, friend.VaultAddress, 2 * Amount.Coin, from: box.Address), "");
    await Block();
    Check("a vault pays the vault of another wallet, which then shows it", friend.Accounts.Any(x => x is { Vault: true, Name: "Vault", Available: 200000000 }) && friend.Activity.Count == 1);
    // Many small coins at once.
    foreach (var round in Enumerable.Range(0, 2))
    {
        for (int i = 0; i < 17; i++) await s3.SendAsync(c, await s3.PlanAsync(c, box.Address, Amount.Coin / 10, 1), "");
        await Block();
    }
    var everything = await s3.PlanAsync(owner, daily, null, from: box.Address);
    var signing = Stopwatch.StartNew();
    await s3.SendAsync(owner, everything, "");
    Check($"the largest payment from a vault, 33 coins, goes out in {signing.Elapsed.TotalSeconds:0.0} s", everything.Inputs.Count == 33);
    await Block();
    Check("tickets of a vault need a validator too", await RefusedAsync(() => s3.PlanTicketAsync(owner, 100 * Amount.Coin, "7d", new string('0', 64), box.Address)) is var said && said.Contains("no such validator"));
    var whole = await Task.Run(async () => { long all = 0; foreach (var one in owner.Accounts) all += (await s3.ChangesAsync(owner, one.Address)).Sum(x => x.Value) == one.Total ? 0 : 1; return all; });
    Check("the changes of the vault add up to its balance", whole == 0);
    // Thieves with one of the two keys.
    await s3.SendAsync(c, await s3.PlanAsync(c, box.Address, 3 * Amount.Coin), "");
    await Block();
    Check("vault coins pay no contract", (await ErrorAsync(() => new ContractService(node, vault, net).PlanAsync(owner, CallKind.MoveIn, "", [], owner.Together + Amount.Coin, 1))).Contains("Not enough GEM") && owner.Available > owner.Together + 2 * Amount.Coin);
    var goal = await s3.PlanAsync(owner, stranger, Amount.Coin, from: box.Address);
    using (var k = vault.Keys(owner.Info))
    using (var thief = new KeyTree(RandomNumberGenerator.GetBytes(32)))
    {
        byte[] Mix(byte[] first, byte[] second) => [.. first[..32], .. second[32..]];
        foreach (var (what, mixed) in new[] { ("ML-DSA", Mix(k.VaultSeed(0), thief.VaultSeed(0))), ("SLH-DSA", Mix(thief.VaultSeed(0), k.VaultSeed(0))) })
        {
            var refused = false;
            try { new Transaction(goal.Inputs, goal.Outputs).Sign(_ => [.. mixed]); } catch (CryptographicException) { refused = true; }
            Check($"with the {what} key alone the wallet signs nothing", refused);
        }
        Check("the private key of a vault has both parts", s3.PrivateKeyOf(owner, box.Address) == Convert.ToHexStringLower(k.VaultSeed(0)));
    }
    // The words alone bring it back.
    using var sixth = Vault.Create(Path.Combine(root, "sixth.dat"), "seventh password");
    var s6 = new WalletService(sixth, node, net);
    var restored = s6.Open(sixth.Add("Back", "ruby", vault.Entropy(owner.Info), true));
    for (int i = 0; i < 50 && restored.Searching; i++) await s6.RefreshAsync();
    await s6.RefreshAsync();
    Check("the words bring the vault back with its coins", restored.Problem is null && restored.VaultAddress == box.Address && restored.Accounts.Single(x => x.Vault).Total == owner.Accounts.Single(x => x.Vault).Total && restored.Total == owner.Total);
}
catch (Exception e) { failed++; Console.WriteLine("FAIL  " + e); }
finally { await node.StopAsync(); }
vault.Dispose();
Directory.Delete(root, true);
Console.WriteLine($"FAILED IN TOTAL: {failed} ({clock.Elapsed.TotalSeconds:0} s)");
return failed;
