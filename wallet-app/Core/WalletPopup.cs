// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

public enum PopupKind { Row, Address, Words, Hint, Text, Password,
    /// <summary>A field of one line that begins with its value, and one for a file, with a button to choose it.</summary>
    Line, File }

/// <summary>One line of the popup. Text and Password are fields; what the person typed comes back in their order.</summary>
public sealed record PopupItem(PopupKind Kind, string Label, string Value = "");

/// <summary>The small window on top of Bitgem Miner, drawn by the Windows and the Linux app.</summary>
public interface IPopup
{
    /// <summary>One button for each choice, the first one stands out. Null when the person closed it.</summary>
    Task<string?> ChooseAsync(string title, string text, IReadOnlyList<(string Key, string Label)> choices);
    /// <summary>Stays open until <paramref name="act"/> worked or the person closed it, and shows what went wrong.</summary>
    /// <param name="final">Once begun it cannot be called back, so it cannot be closed meanwhile.</param>
    Task<bool> ShowAsync(string title, string text, IReadOnlyList<PopupItem> items, string yes, Func<IReadOnlyList<string>, CancellationToken, Task> act, bool final = false);
    /// <summary>What goes on now, on the button that was pressed.</summary>
    void Tell(string text);
}

/// <param name="Soon">Mined or received, and not ready to spend yet.</param>
public sealed record GemBalance(long Available, long Soon)
{
    public string Text => $"Balance {Amount.Short(Available)} GEM" + (Soon > 0 ? $" · {Amount.Short(Soon)} not ready yet" : "");
}

/// <summary>The wallets of this computer for Bitgem Miner: the same encrypted file as Bitgem Wallet, opened with its password only
/// for the moment of a question.</summary>
public sealed class MinerWallet(string folder, Node node, Network net)
{
    private string FilePath => Path.Combine(folder, "wallets.dat");
    /// <summary>In Bitgem Miner VPS: the wallets are on the VPS, which opens them there. Second: whether it has any.</summary>
    public (EngineLink Link, Func<bool> Has)? Far { get; set; }
    public bool Exists => Far is { } far ? far.Has() : File.Exists(FilePath);
    public Network Net => net;

    private readonly Dictionary<string, string> _ids = [];
    private sealed record Look(int Height, DateTime At, GemBalance? Balance);
    private readonly Dictionary<(string, bool), Look> _seen = [];
    private bool _looking;

    /// <summary>What an address has, as last seen, or null while that is not known. Looks again in the background, one at a time.</summary>
    /// <param name="height">The newest block.</param>
    /// <param name="alone">Only this address, not the whole wallet that it belongs to.</param>
    public GemBalance? BalanceOf(string address, int height, bool alone = false)
    {
        if (address.Length == 0) return null;
        var last = _seen.GetValueOrDefault((address, alone));
        bool cheap = net.Practice || !alone && _ids.ContainsKey(address);
        if (!_looking && (last is null || DateTime.UtcNow - last.At > TimeSpan.FromSeconds(cheap || last.Height != height ? 5 : 60))) _ = LookAsync(address, height, alone, last?.Balance);
        return last?.Balance;
    }

    private async Task LookAsync(string address, int height, bool alone, GemBalance? balance)
    {
        _looking = true;
        try { balance = await Task.Run(() => ReadAsync(address, alone)); }
        catch (Exception e) when (e is RpcException or HttpRequestException or WalletException or IOException or UnauthorizedAccessException or OperationCanceledException or KeyNotFoundException) { _ids.Remove(address); }
        finally { (_seen[(address, alone)], _looking) = (new(height, DateTime.UtcNow, balance), false); }
    }

    private async Task<GemBalance> ReadAsync(string address, bool alone)
    {
        string? id = null;
        // A vault pays for itself: the other coins of its wallet do not count.
        alone |= Bech32m.IsVault(address, net);
        if (!alone && !_ids.TryGetValue(address, out id) && (id = await FindAsync(address)) is not null) _ids[address] = id;
        if (id is not null)
        {
            var b = (await node.CallAsync("getbalances", id, default)).GetProperty("mine");
            long Of(string part) => ValidatorKeys.Ors(b.GetProperty(part));
            return new(Of("trusted"), Of("untrusted_pending") + Of("immature"));
        }
        // Not a wallet that this node follows, such as one on a phone: only the coins of this one address are known.
        var s = await node.CallAsync("scantxoutset", "start", new[] { $"addr({address})" });
        int tip = s.GetProperty("height").GetInt32();
        var coins = s.GetProperty("unspents").EnumerateArray().Select(u => (Gem: ValidatorKeys.Ors(u.GetProperty("amount")), Ready: !u.GetProperty("coinbase").GetBoolean() || u.GetProperty("height").GetInt32() <= tip - net.Maturity)).ToList();
        return new(coins.Where(c => c.Ready).Sum(c => c.Gem), coins.Where(c => !c.Ready).Sum(c => c.Gem));
    }

    /// <summary>The wallet in the node that watches this address. Bitgem Wallet makes one for each of its wallets; they hold no keys.</summary>
    private async Task<string?> FindAsync(string address)
    {
        var open = (await node.CallAsync("listwallets")).EnumerateArray().Select(n => n.GetString()).ToHashSet();
        foreach (var name in (await node.CallAsync("listwalletdir")).GetProperty("wallets").EnumerateArray().Select(w => w.GetProperty("name").GetString()!).Where(n => n.Length == 16 && n.All(char.IsAsciiHexDigitLower)))
        {
            try
            {
                if (!open.Contains(name)) await node.CallAsync("loadwallet", name);
                if ((await node.CallAsync("getaddressinfo", name, default, address)).GetProperty("ismine").GetBoolean()) return name;
            }
            catch (RpcException) { } // damaged, or just now in work by Bitgem Wallet
        }
        return null;
    }

    private string AddressOf(Vault v, WalletInfo w) { using var k = v.Keys(w); return k.Address(0, 0, net); }

    /// <summary>The vault of a wallet that has one in its list of accounts, or null.</summary>
    private string? VaultOf(Vault v, WalletInfo w)
    {
        if (!net.Vaults || w.SingleKey) return null;
        using var k = v.Keys(w);
        var address = Bech32m.IsVault(w.VaultAddress, net) ? w.VaultAddress : k.VaultAddress(0, net);
        return w.Accounts.Any(a => a.Address == address) ? address : null;
    }

    /// <summary>The wallets with GEM and the address of each for bonds and rewards (WalletService.StakeOwner), and their vaults.</summary>
    public Task<List<(string Name, string Address)>> AddressesAsync(string password) => Task.Run(async () =>
    {
        if (Far is { } far) return [.. (await far.Link.CallAsync("w.addresses", password)).EnumerateArray().Select(w => (w[0].GetString()!, w[1].GetString()!))];
        using var v = Vault.Open(FilePath, password);
        return v.Wallets.Where(w => w.HasGem).SelectMany(w => VaultOf(v, w) is { } box ? new[] { (w.Name, AddressOf(v, w)), (w.Name + " · Vault", box) } : [(w.Name, AddressOf(v, w))]).ToList();
    });

    /// <summary>Adds a wallet and gives its address. Words or a key that are here already give the wallet that has them.</summary>
    public Task<string> AddAsync(string password, byte[] secret, bool restored, bool singleKey = false) => Task.Run(async () =>
    {
        if (Far is { } far) return (await far.Link.CallAsync("w.add", password, Convert.ToBase64String(secret), restored, singleKey)).GetString()!;
        using var v = Exists ? Vault.Open(FilePath, password) : Vault.Create(FilePath, password);
        foreach (var w in v.Wallets.Where(w => w.HasGem && w.SingleKey == singleKey))
        {
            var e = v.Entropy(w);
            bool same = e.AsSpan().SequenceEqual(secret);
            CryptographicOperations.ZeroMemory(e);
            if (same) return AddressOf(v, w);
        }
        var name = "Main wallet";
        for (int n = 2; v.Wallets.Any(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); n++) name = $"Wallet {n}";
        return AddressOf(v, v.Add(name, "emerald", secret, restored, singleKey));
    });

    /// <summary>The bond that a wallet can make now, or the validator that it has already.</summary>
    public async Task<MinerBond> OpenAsync(string password, ValidatorRequest r, CancellationToken stop)
    {
        if (Far is { } far)
        {
            var b = await far.Link.CallAsync("w.bond", stop, password, r);
            return new(b.GetProperty("Wallet").GetString()!, b.GetProperty("IsThere").GetBoolean(), b.GetProperty("Fee").GetString()!, _ => far.Link.CallAsync("w.go"), () => _ = far.Link.TellAsync("w.close", []));
        }
        return await OpenAsync(password, r.Address, async (v, service, w) =>
        {
            var own = await service.ValidatorAsync(w);
            var plan = own is null ? (await service.PlanBondAsync(w, r)).Plan : null;
            // With "about" when a small payment to the validator address has to go first.
            var fee = plan is null ? "" : (service.Signs(plan, r.Address) ? "" : "about ") + Amount.Format(plan.Fee) + " GEM";
            return new MinerBond(w.Info.Name, own is not null, fee, async keyFile =>
            {
                var number = own?.Number ?? await service.BondAsync(w, r, "Stake: validator bond");
                try { service.GiveValidatorKey(w, number, own?.Owner ?? r.Address, keyFile, own is null); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new WalletException($"The key could not be saved ({e.Message}). Press the button again after the next block."); }
            }, v.Dispose);
        }, stop);
    }

    /// <summary>More GEM for the bond of the validator that this Miner has.</summary>
    public async Task<MinerAdd> OpenAddAsync(string password, string owner, string id, int gem, CancellationToken stop)
    {
        if (Far is { } far)
        {
            var m = await far.Link.CallAsync("w.more", stop, password, owner, id, gem);
            string Of(string name) => m.GetProperty(name).GetString()!;
            return new(Of("Wallet"), Of("Fee"), Of("After"), Of("Lock"), () => far.Link.CallAsync("w.go"), () => _ = far.Link.TellAsync("w.close", []));
        }
        return await OpenAsync(password, owner, async (v, service, w) =>
        {
            if (await service.ValidatorAsync(w) is not { } own || own.Id != id) throw new WalletException("This wallet did not make this validator.");
            var plan = await service.PlanBondAddAsync(w, own, gem);
            return new MinerAdd(w.Info.Name, Amount.Format(plan.Fee) + " GEM", Amount.Short(ValidatorKeys.Ors(own.Info.GetProperty("bond")) + gem * Amount.Coin) + " GEM",
                ValidatorLook.LockName(own.Info.GetProperty("days").GetInt32()), () => service.SendAsync(w, plan, "Stake: GEM added to the validator bond"), v.Dispose);
        }, stop);
    }

    private async Task<T> OpenAsync<T>(string password, string address, Func<Vault, WalletService, OpenWallet, Task<T>> then, CancellationToken stop)
    {
        var v = await Task.Run(() => Vault.Open(FilePath, password), stop);
        try
        {
            var info = v.Wallets.FirstOrDefault(w => w.HasGem && (AddressOf(v, w) == address || VaultOf(v, w) == address)) ?? throw new WalletException("The connected wallet is not on this computer any more. Press Connected, disconnect it, and connect another one.");
            var service = new WalletService(v, node, net);
            var w = await Task.Run(() => service.Open(info), stop);
            while (true)
            {
                await service.RefreshAsync(stop);
                if (w.Ready) break;
                if (w.Problem is { } p) throw new WalletException(p);
                await Task.Delay(1000, stop);
            }
            return await then(v, service, w);
        }
        catch { v.Dispose(); throw; }
    }
}

/// <summary>An open wallet with a planned bond.</summary>
/// <param name="isThere">The wallet is a validator already; then only its key is given.</param>
/// <param name="go">Locks the GEM, or takes the bond that is there, and leaves the validator's key in this file for the Miner.</param>
public sealed class MinerBond(string wallet, bool isThere, string fee, Func<string, Task> go, Action close) : IDisposable
{
    public string Wallet => wallet;
    public bool IsThere => isThere;
    public string Fee => fee;
    public Task GoAsync(string keyFile) => go(keyFile);
    public void Dispose() => close();
}

/// <summary>An open wallet with a planned addition to its bond.</summary>
public sealed class MinerAdd(string wallet, string fee, string after, string lockTime, Func<Task> go, Action close) : IDisposable
{
    public string Wallet => wallet;
    public string Fee => fee;
    public string After => after;
    public string Lock => lockTime;
    public Task GoAsync() => go();
    public void Dispose() => close();
}

/// <summary>What the popup asks, step by step.</summary>
public sealed class WalletPopup(IPopup ui, MinerWallet wallet, string keyFile, string place = "this PC")
{
    public const string Phone = "phone";

    /// <summary>The address of the wallet that the person chose or made; <see cref="Phone"/> for the wallet on a phone; null for none.</summary>
    public async Task<string?> ConnectAsync()
    {
        List<(string, string)> ways = [("create", "Create wallet"), ("import", "Import wallet"), (Phone, "QR code for your phone")];
        if (wallet.Exists) ways.Insert(0, ("use", "Use my wallet"));
        return await ui.ChooseAsync("Connect a wallet", "It locks the GEM and gets the reward.", ways) switch
        {
            "use" => await UseAsync(),
            "create" => await CreateAsync(),
            "import" => await ImportAsync(),
            Phone => Phone,
            _ => null,
        };
    }

    private async Task<string?> UseAsync()
    {
        List<(string Name, string Address)> all = [];
        if (!await ui.ShowAsync("Use my wallet", "", [new(PopupKind.Password, "Wallet password"), new(PopupKind.Hint, Known)], "Continue", async (t, _) =>
        {
            all = await wallet.AddressesAsync(t[0]);
            if (all.Count == 0) throw new WalletException("There is no wallet with GEM yet. Close this and create or import one.");
        })) return null;
        var one = all[0];
        if (all.Count > 1)
        {
            if (await ui.ChooseAsync("Which wallet?", "", [.. all.Select((w, i) => (i.ToString(), w.Name))]) is not { } n) return null;
            one = all[int.Parse(n)];
        }
        return await ui.ShowAsync("Connect to Bitgem Miner?", "", [new(PopupKind.Row, "Wallet", one.Name), new(PopupKind.Address, "Address", one.Address),
            new(PopupKind.Hint, "To lock GEM, the Miner asks for your password again.")], "Connect", (_, _) => Task.CompletedTask) ? one.Address : null;
    }

    /// <summary>The fields for the password: the known one, or a new one when this computer has no wallets yet.</summary>
    private PopupItem[] Passwords() => wallet.Exists
        ? [new(PopupKind.Password, "Wallet password"), new(PopupKind.Hint, Known)]
        : [new(PopupKind.Password, "New wallet password"), new(PopupKind.Password, "Password again"), new(PopupKind.Hint, wallet.Far is null ? "At least 8 characters. It locks your wallets on this PC, also in Bitgem Wallet." : "At least 8 characters. It locks your wallet on your VPS.")];

    private string Known => wallet.Far is null ? "The password of Bitgem Wallet on this PC." : "The password of the wallet on your VPS.";

    private static string Password(IEnumerable<string> typed)
    {
        var p = typed.ToList();
        if (p.Count > 1) { Vault.CheckNew(p[0]); if (p[0] != p[1]) throw new WalletException("The two passwords are not the same."); }
        return p[0];
    }

    private async Task<string?> CreateAsync()
    {
        var entropy = RandomNumberGenerator.GetBytes(32);
        try
        {
            var words = RecoveryWords.FromEntropy(entropy);
            if (!await ui.ShowAsync("Recovery words", "Write these 24 words on paper, in this order. Whoever has them has your GEM, and without them nobody can help you.", [new(PopupKind.Words, "", string.Join(' ', words))], "I wrote them down", (_, _) => Task.CompletedTask)) return null;
            var ask = Enumerable.Range(0, 24).OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).Take(3).Order().ToArray();
            string? address = null;
            return await ui.ShowAsync("Check your words", "", [.. ask.Select(i => new PopupItem(PopupKind.Text, $"Word {i + 1}")), .. Passwords()], "Create and connect", async (t, _) =>
            {
                for (int k = 0; k < 3; k++) if (!t[k].Trim().Equals(words[ask[k]], StringComparison.OrdinalIgnoreCase)) throw new WalletException($"Word {ask[k] + 1} is not correct.");
                address = await wallet.AddAsync(Password(t.Skip(3)), entropy, false);
            }) ? address : null;
        }
        finally { CryptographicOperations.ZeroMemory(entropy); }
    }

    private async Task<string?> ImportAsync()
    {
        string? address = null;
        string password = "";
        byte[] key = [];
        try
        {
            if (!await ui.ShowAsync("Import wallet", "", [new(PopupKind.Text, "Recovery words or private key", "12 or 24 words with spaces between them, or the 64 characters of a GEM private key"), .. Passwords()], "Import and connect", async (t, _) =>
            {
                password = Password(t.Skip(1));
                var typed = t[0].Trim();
                if (typed.Length > 0 && !typed.Any(char.IsWhiteSpace))
                {
                    key = PrivateKey.Parse(typed);
                    if (wallet.Exists) await wallet.AddressesAsync(password); // says now when the password is wrong
                    return;
                }
                var entropy = RecoveryWords.ToEntropy(typed);
                try { address = await wallet.AddAsync(password, entropy, true); }
                finally { CryptographicOperations.ZeroMemory(entropy); }
            })) return null;
            if (key.Length == 0) return address;
            // A mistyped key is a different key, not an error: only its address shows whether it is the right one.
            string of;
            using (var tree = new KeyTree(key, true)) of = tree.Address(0, 0, wallet.Net);
            return await ui.ShowAsync("Is this your address?", "", [new(PopupKind.Address, "Address of this private key", of),
                new(PopupKind.Hint, "If it is another one, the key has a typing mistake. This wallet has no recovery words: keep the private key safe.")], "Yes, connect",
                async (_, _) => address = await wallet.AddAsync(password, key, true, true)) ? address : null;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Adds GEM to the bond that is there. Gives how much was sent, 0 for nothing.</summary>
    public async Task<int> AddAsync(string owner, string id)
    {
        MinerAdd? add = null;
        int gem = 0;
        try
        {
            if (!await ui.ShowAsync("Add GEM to the lock", "", [new(PopupKind.Text, "GEM to add", $"Such as 1,000, in steps of {ValidatorService.StepGem}"), new(PopupKind.Password, "Wallet password")], "Continue", async (t, stop) =>
            {
                var typed = ValidatorService.ParseGem(t[0]);
                if (ValidatorService.AddProblem(typed) is { } wrong) throw new WalletException(wrong);
                var a = await wallet.OpenAddAsync(t[1], owner, id, typed!.Value, stop);
                if (stop.IsCancellationRequested) a.Dispose(); else (add, gem) = (a, typed.Value);
            }) || add is null) return 0;
            var open = add;
            return await ui.ShowAsync($"Add {ValidatorService.Gems(gem)}?", "", [
                new(PopupKind.Row, "From", open.Wallet), new(PopupKind.Row, "Locked then", open.After), new(PopupKind.Row, "Network fee", open.Fee), new(PopupKind.Row, "Lock begins again", open.Lock),
                new(PopupKind.Hint, $"The new GEM count after one day. From now on all {open.After} are locked for {open.Lock} again: redeeming sooner costs 5% of all of it.")],
                $"Add {ValidatorService.Gems(gem)}", (_, _) => open.GoAsync(), true) ? gem : 0;
        }
        finally { add?.Dispose(); }
    }

    /// <summary>Opens the wallet with its password, shows what will be locked, and locks it.</summary>
    public async Task<bool> BondAsync(ValidatorRequest r)
    {
        MinerBond? bond = null;
        try
        {
            if (!await ui.ShowAsync("Become a validator", "", [new(PopupKind.Password, "Wallet password"), new(PopupKind.Hint, "A wallet that was imported just now first looks for its GEM. That can take a while.")], "Continue",
                async (t, stop) => { var b = await wallet.OpenAsync(t[0], r, stop); if (stop.IsCancellationRequested) b.Dispose(); else bond = b; }) || bond is null) return false;
            var open = bond;
            if (open.IsThere)
                return await ui.ShowAsync($"Use your validator on {place}?", $"{open.Wallet} has a validator already. This Miner gets its key and signs with it.", [new(PopupKind.Hint, "Only if no other PC uses the key, or that PC is off. Two at once would lose the validator.")], $"Use on {place}", (_, _) => open.GoAsync(keyFile), true);
            return await ui.ShowAsync($"Lock {ValidatorService.Gems(r.Gem)}?", "", [
                new(PopupKind.Row, "From", open.Wallet), new(PopupKind.Row, "Lock", $"{ValidatorService.Gems(r.Gem)} · {ValidatorLook.LockName(r.Days)}"), new(PopupKind.Row, "For signing fees", $"{Amount.Short(ValidatorService.FeeMoney)} GEM"), new(PopupKind.Row, "Network fee", open.Fee),
                new(PopupKind.Row, "At the end", r.Renew ? "Locks again" : "Becomes free"), new(PopupKind.Address, "Validator address", r.Address), new(PopupKind.Address, "Reward address", r.RewardTo),
                new(PopupKind.Hint, $"You can redeem at any time in Bitgem Wallet, under Stake{(wallet.Far is null ? "" : ", with the same recovery words")}: it takes 7 days, and before the end of the lock it costs 5%.")], $"Lock {ValidatorService.Gems(r.Gem)}", (_, _) => open.GoAsync(keyFile), true);
        }
        finally { bond?.Dispose(); }
    }
}
