// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Diagnostics;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>The engine on a server, through real SSH: connect with a password, choose the app password there, a wallet and a validator there, close the app, open it again, remove.
/// It needs a Linux server with a throw-away user who has sudo; the practice network is used.</summary>
internal static class VpsTests
{
    private static int _failed;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static void Check(string what, bool ok) { if (!ok) _failed++; Console.WriteLine($"{(ok ? "ok    " : "FAILED")} {Clock.Elapsed.TotalSeconds,5:0.0} s  {what}"); }
    private static async Task<bool> Until(Func<bool> done, double seconds)
    {
        for (var t = Stopwatch.StartNew(); t.Elapsed.TotalSeconds < seconds; await Task.Delay(100)) if (done()) return true;
        return done();
    }

    private sealed record Made(Node Node, MiningService Mining, ValidatorService Validator, MinerWallet Wallet, Vps Vps)
    {
        public async Task CloseAsync() { await Vps.CloseAsync(); await Validator.CloseAsync(); await Mining.CloseAsync(); Mining.Dispose(); Node.Dispose(); }
    }

    private static Made App(string programs, string root, string ssh)
    {
        var net = Network.Local;
        // As in the app: there is no node beside it.
        var node = new Node(Path.Combine(programs, "none"), Path.Combine(root, "node"), net);
        var m = new MiningService(node, net, Path.Combine(programs, "none"), Path.Combine(root, "miner.json"), () => false, () => false);
        var v = new ValidatorService(Path.Combine(root, "validator"), Path.Combine(root, "wallet"), net, m.NodeAsync, m.Note, () => m.Works);
        var w = new MinerWallet(Path.Combine(root, "wallet"), node, net);
        var vps = new Vps(Path.Combine(root, "vps"), programs, net, node, m, v) { Ssh = ssh, KeyPath = Path.Combine(root, "keys", "miner-key") };
        vps.Load(w);
        m.Begin();
        v.Begin();
        return new(node, m, v, w, vps);
    }

    /// <summary>The key that the app makes: shown, made again, pasted at the provider, used to connect, and changed while it mines.</summary>
    /// <param name="provider">A shell script that plays the provider: "paste &lt;key&gt;", "refuse &lt;key&gt;" (takes no other key), "accept", "show".</param>
    public static async Task<int> RunKeyAsync(string root, string server, string programs, string ssh, string provider)
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        async Task<string> Provider(params string[] what)
        {
            var i = new ProcessStartInfo("wsl.exe") { RedirectStandardOutput = true };
            foreach (var x in new[] { "-u", "root", "--", "bash", provider }.Concat(what)) i.ArgumentList.Add(x);
            using var p = Process.Start(i)!;
            return await p.StandardOutput.ReadToEndAsync();
        }
        async Task<string?> Problem(Func<Task> act) { try { await act(); return null; } catch (Exception e) when (e is WalletException or RpcException or HttpRequestException) { return e.Message; } }
        static string Body(string key) => key.Split(' ')[1];
        static void Tell(string s) { }
        var a = App(programs, root, ssh);
        try
        {
            Check("no key is shown at first", a.Vps.KeyFor("root") is null);
            await a.Vps.CreateKeyAsync("root", false);
            var one = a.Vps.KeyFor(a.Vps.KeyUser)!;
            Check($"made, for the user {a.Vps.KeyUser}: {one}", one.StartsWith("ssh-ed25519 ") && one.EndsWith(" miner") && a.Vps.KeyFor("bot")!.EndsWith(" bot"));
            a.Vps.KeepUser("bot");
            await a.CloseAsync();
            a = App(programs, root, ssh);
            var file = Path.Combine(root, "keys", "miner-key");
            await a.CloseAsync();
            foreach (var end in new[] { "", ".pub" }) File.Move(file + end, Path.Combine(root, "vps", "id_ed25519" + end));
            a = App(programs, root, ssh);
            Check("a key at the place of before is brought to the new one", File.Exists(file) && File.Exists(file + ".pub") && !File.Exists(Path.Combine(root, "vps", "id_ed25519")));
            Check("still there after the app was closed", !a.Vps.Known && a.Vps.KeyUser == "bot" && Body(a.Vps.KeyFor("bot")!) == Body(one));
            a.Vps.LeaveKey();
            Check("back to a password", a.Vps.KeyFor("bot") is null);
            await a.Vps.CreateKeyAsync("root", false);
            Check("the same key comes back", Body(a.Vps.KeyFor("miner")!) == Body(one));
            await a.Vps.CreateKeyAsync("miner", true);
            var two = a.Vps.KeyFor("miner")!;
            Check("New key makes another one", Body(two) != Body(one));
            var denied = await Problem(() => a.Vps.ConnectAsync(server, "miner", "", "", Tell, default));
            Check($"before it is pasted: {denied}", denied?.StartsWith("The VPS did not accept this key") == true && !a.Vps.Known && a.Vps.KeyFor("miner") == two);
            await Provider("paste", Body(two));
            string? trouble;
            var real = File.ReadAllLines(Path.Combine(programs, Vps.PackageFile));
            foreach (var (what, hash, url) in new[] { ("a file that somebody changed", new string('0', 64), real[2]), ("no file there", real[0], real[2] + ".gone") })
            {
                await a.CloseAsync();
                var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
                File.WriteAllLines(Path.Combine(other, Vps.PackageFile), [hash, real[1], url]);
                a = App(other, root, ssh);
                trouble = await Problem(() => a.Vps.ConnectAsync(server, "miner", "", "", Tell, default));
                Check($"{what}: {trouble}", trouble?.Contains(what[0] == 'a' ? "Nothing was installed" : "could not download") == true && !a.Vps.Known);
            }
            await a.CloseAsync();
            a = App(programs, root, ssh);
            var told = new List<string>();
            trouble = await Problem(() => a.Vps.ConnectAsync(server, "miner", "", "", told.Add, default));
            Console.WriteLine("       " + string.Join(" | ", told));
            Check($"connected with it {trouble}", trouble is null && a.Vps.Connected && a.Vps.KeyFor("miner") is null);
            if (trouble is not null) return 1;
            await a.Vps.Lock.SetAsync("", Guid.NewGuid().ToString("N"));
            a.Mining.SetAddress(PoolTests.NewAddress(Network.Local));
            a.Mining.SetMode(MineMode.Alone);
            a.Mining.Start();
            Check("it mines there", await Until(() => a.Mining.Linked && a.Mining.State == MiningState.Mining, 30));

            await Provider("refuse", Body(two));
            trouble = await Problem(() => a.Vps.ChangeKeyAsync(Tell, default));
            var keys = await Provider("show");
            Check($"a key that does not work is not taken: {trouble}", trouble?.StartsWith("The VPS did not take the new key") == true && keys.Contains(Body(two)) && keys.Split("ssh-ed25519").Length == 3 && File.ReadAllText(file + ".pub").Contains(Body(two)));
            await Provider("accept");
            var before = a.Mining.Elapsed;
            trouble = await Problem(() => a.Vps.ChangeKeyAsync(Tell, default));
            keys = await Provider("show");
            var three = File.ReadAllText(file + ".pub");
            Check($"changed {trouble}", trouble is null && Body(three) != Body(two) && keys.Contains(Body(three)) && !keys.Contains(Body(two)));
            Check("the line of Google went with its key, the other key stays", keys.Split("# Added by Google").Length == 2 && keys.Contains("OTHERKEY") && keys.IndexOf("# Added by Google") < keys.IndexOf("OTHERKEY"));
            await Task.Delay(1500);
            Check("it mined all the time", a.Mining.State == MiningState.Mining && a.Mining.Elapsed > before);
            await a.CloseAsync();
            a = App(programs, root, ssh);
            Check("the app opens again with the new key", await Until(() => a.Vps.Connected && a.Mining.State == MiningState.Mining, 12));

            // The provider gives the VPS another address. In the stand-in every address is the same server, but .98 is another one and .99 does not answer.
            string hosts = Path.Combine(root, "vps", "known_hosts"), saved = Path.Combine(root, "vps", "vps.json"), old = "192.0.2.10 ssh-ed25519 AAAAone\n192.0.2.10 ecdsa-sha2-nistp256 AAAAtwo\n";
            File.WriteAllText(hosts, old);
            var held = File.ReadAllText(saved);
            foreach (var bad in new[] { "192.0.2.99", "192.0.2.98", "not an address" })
            {
                trouble = await Problem(() => a.Vps.ChangeAddressAsync(bad, Tell, default));
                Check($"{bad}: {trouble}", trouble is not null && a.Vps.Name == server && File.ReadAllText(hosts) == old && File.ReadAllText(saved) == held);
            }
            Check("the old address works on", await Until(() => a.Vps.Connected, 12));
            trouble = await Problem(() => a.Vps.ChangeAddressAsync("192.0.2.20:2222", Tell, default));
            Check($"moved {trouble}", trouble is null && a.Vps.Connected && a.Vps.Name == "192.0.2.20:2222" && a.Mining.State == MiningState.Mining);
            Check("the same identity is asked for there", File.ReadAllLines(hosts) is ["[192.0.2.20]:2222 ssh-ed25519 AAAAone", "[192.0.2.20]:2222 ecdsa-sha2-nistp256 AAAAtwo"]);
            await a.CloseAsync();
            a = App(programs, root, ssh);
            Check("and it is remembered", a.Vps.Name == "192.0.2.20:2222" && await Until(() => a.Vps.Connected, 12));
        }
        finally { await a.CloseAsync(); }
        Directory.Delete(root, true);
        Console.WriteLine($"{_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    public static async Task<int> RunAsync(string root, string server, string user, string passwordFile, string programs, string ssh = "ssh")
    {
        if (Directory.Exists(root)) throw new Exception($"The test folder still exists: {root}");
        var net = Network.Local;
        var password = File.ReadAllText(passwordFile).Trim();
        string last = "";
        void Tell(string s) { if (s.Split('·')[0] != last) { last = s.Split('·')[0]; Console.WriteLine($"       {Clock.Elapsed.TotalSeconds,5:0.0} s  {s}"); } }
        async Task<string?> Problem(Func<Task> act) { try { await act(); return null; } catch (Exception e) when (e is WalletException or RpcException or HttpRequestException) { return e.Message; } }
        const string First = "Type the password of Bitgem Miner";
        string door = Guid.NewGuid().ToString("N"), other = Guid.NewGuid().ToString("N"), purse = Guid.NewGuid().ToString("N");
        var a = App(programs, root, ssh);
        try
        {
            Check("nothing runs before a VPS is connected", !a.Vps.Known && !a.Mining.Linked && a.Mining.Remote);
            var wrong = await Problem(() => a.Vps.ConnectAsync(server, user, "not the password", "", Tell, default));
            Check($"a wrong password: {wrong}", wrong == "The VPS did not accept this user and password." && !a.Vps.Known);
            var trouble = await Problem(() => a.Vps.ConnectAsync(server, user, password, "", Tell, default));
            Check($"connected and installed {trouble}", trouble is null && a.Vps.Known && a.Vps.Connected);
            if (trouble is not null) return 1;
            Check("there is no app password yet", !a.Vps.Lock.Exists);
            Check("without one the engine takes no commands", (await Problem(() => a.Node.CallAsync("getblockcount")))?.StartsWith(First) == true);

            // The password is on the VPS.
            Check($"a short one is refused: {await Problem(() => a.Vps.Lock.SetAsync("", "short"))}", !a.Vps.Lock.Exists);
            await a.Vps.Lock.SetAsync("", door);
            Check("chosen, and the VPS has it", await Until(() => a.Vps.Lock.Exists, 5));
            string mine = PoolTests.NewAddress(net), thief = PoolTests.NewAddress(net);
            a.Mining.SetAddress(mine);
            Check("the address is there", await Until(() => a.Mining.Linked && a.Mining.Data.Address == mine, 5));
            await Task.Delay(1500);
            a.Mining.SetAddress(thief);
            await Task.Delay(2500);
            Check("another address is refused by the VPS without the password", a.Mining.Data.Address == mine);
            Check($"and with a wrong one: {await Problem(() => a.Vps.Lock.AllowAsync("wrong password"))}", a.Mining.Data.Address == mine);
            await a.Vps.Lock.AllowAsync(door);
            a.Mining.SetAddress("");
            await Task.Delay(1500);
            Check("with the password it can be changed", a.Mining.Data.Address == "");

            // The wallet is on the VPS too.
            Check("no wallet yet", !a.Wallet.Exists);
            var entropy = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var owner = await a.Wallet.AddAsync(purse, (byte[])entropy.Clone(), false);
            string expected;
            using (var k = new KeyTree(entropy)) expected = k.Address(0, 0, net);
            Check("the wallet is made there", owner == expected && await Until(() => a.Wallet.Exists, 5) && !Directory.Exists(Path.Combine(root, "wallet")));
            Check($"it needs its password: {await Problem(() => a.Wallet.AddressesAsync("wrong password"))}", (await a.Wallet.AddressesAsync(purse)).Single().Address == owner);
            a.Mining.SetRedeem(owner);
            a.Mining.SetAddress(owner);
            for (int i = 0; i < 26; i++) await a.Node.CallAsync("generatetoaddress", 10, owner);
            using (var vault = Vault.Create(Path.Combine(root, "join.dat"), purse))
            {
                var s = new WalletService(vault, a.Node, net);
                await ExplorerTests.JoinCoinsAsync(s, s.Open(vault.Add("Miner", "emerald", (byte[])entropy.Clone(), false)), owner);
            }
            var reward = PoolTests.NewAddress(net);
            var r = new ValidatorRequest(owner, 30, 5, true, "Test", DateTime.UtcNow, reward);
            Check($"the bond needs the wallet's password: {await Problem(() => a.Wallet.OpenAsync("wrong password", r, default))}", !a.Validator.Known || a.Validator.KeyId is null);
            using (var bond = await a.Wallet.OpenAsync(purse, r, default))
            {
                Check($"the bond is planned there: {bond.Wallet}, fee {bond.Fee}", !bond.IsThere && bond.Fee.Contains("GEM"));
                await bond.GoAsync("");
            }
            await a.Node.CallAsync("generatetoaddress", 1, owner);
            Check("the validator is on the VPS, with the reward address asked for", await Until(() => a.Validator.KeyId is not null && a.Validator.Owner == owner && a.Validator.RewardTo == reward, 20));
            using (var add = await a.Wallet.OpenAddAsync(purse, owner, a.Validator.KeyId!, 100, default)) { Check($"adding GEM: {add.After}, {add.Fee}", add.After.StartsWith("10,100")); await add.GoAsync(); }
            await a.Node.CallAsync("generatetoaddress", 1, owner);
            Check("GEM were added", await Until(() => a.Validator.Info?.GetProperty("bond").GetDecimal() == 10_100, 15));
            Check("no password is in a file of the app", Directory.GetFiles(root, "*", SearchOption.AllDirectories).All(f => { try { var s = File.ReadAllText(f); return !s.Contains(password) && !s.Contains(door) && !s.Contains(purse); } catch (IOException) { return true; } }));

            a.Mining.SetMode(MineMode.Alone);
            a.Mining.Start();
            Check("it mines there", await Until(() => a.Mining.Linked && a.Mining.State == MiningState.Mining, 30));
            Check($"{a.Vps.Name} | {a.Vps.Computer} | same version {!a.Vps.Older}", !a.Vps.Older && a.Mining.Cores > 0);

            // The app is closed; the VPS goes on, and asks for the password again.
            var before = a.Mining.Elapsed;
            await a.CloseAsync();
            await Task.Delay(2500);
            a = App(programs, root, ssh);
            Check("the app opens again and it mined all the time", await Until(() => a.Mining.Linked && a.Mining.State == MiningState.Mining, 12) && a.Mining.Elapsed - before > TimeSpan.FromSeconds(2));
            a.Mining.Stop();
            await Task.Delay(2500);
            Check("locked, not even Stop is taken", a.Mining.State == MiningState.Mining && (await Problem(() => a.Wallet.AddressesAsync(purse)))?.StartsWith(First) == true);
            Check($"a wrong password: {await Problem(() => a.Vps.Lock.OpenAsync("wrong password"))}", (await Problem(() => a.Node.CallAsync("getblockcount")))?.StartsWith(First) == true);
            await a.Vps.Lock.OpenAsync(door);
            Check("the right one opens it", (await a.Node.CallAsync("getblockcount")).GetInt32() > 260);

            // A lost connection comes back without asking the person.
            foreach (var p in Process.GetProcessesByName("ssh").Where(p => p.StartTime > DateTime.Now.AddSeconds(-30))) p.Kill(true);
            Check("a lost connection is seen", await Until(() => !a.Mining.Linked, 5));
            Check("and made again, still open", await Until(() => a.Mining.Linked, 15) && await Problem(() => a.Node.CallAsync("getblockcount")) is null);
            Check($"changing the password needs the old one: {await Problem(() => a.Vps.Lock.SetAsync("wrong password", other))}", true);
            await a.Vps.Lock.SetAsync(door, other);
            Check("changed", await Problem(() => a.Vps.Lock.OpenAsync(door)) is not null && await Problem(() => a.Vps.Lock.OpenAsync(other)) is null);
            trouble = await Problem(() => a.Vps.UpdateAsync(Tell, default));
            Check($"after a restart of the engine it mines again by itself {trouble}", trouble is null && await Until(() => a.Mining.Linked && a.Mining.State == MiningState.Mining, 30));

            // Forgotten: who can sign in to the server chooses a new one.
            Check($"not with a wrong server password: {await Problem(() => a.Vps.ForgetLockAsync("nope", "", default))}", await Until(() => a.Vps.Lock.Exists, 12));
            trouble = await Problem(() => a.Vps.ForgetLockAsync(password, "", default));
            Check($"a new one can be chosen, the rest stays {trouble}", trouble is null && !a.Vps.Lock.Exists && a.Wallet.Exists && a.Mining.Data.Address == owner);
            await a.Vps.Lock.SetAsync("", door);
            trouble = await Problem(() => a.Vps.RemoveAsync(Tell));
            Check($"removed {trouble}", trouble is null && !a.Vps.Known && !File.Exists(Path.Combine(root, "vps", "vps.json")));
        }
        finally { await a.CloseAsync(); }
        Directory.Delete(root, true);
        Console.WriteLine($"{_failed} failed");
        return _failed == 0 ? 0 : 1;
    }
}
