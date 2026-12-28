// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

public enum ActivityKind { Received, Sent, Mined }
public sealed record Activity(ActivityKind Kind, string TxId, string Address, long Value, long Fee, DateTimeOffset Time, int Confirmations, bool Maturing, bool Failed, int Block, string? OtherWallet);
/// <summary>An address of a wallet and the coins on it, mined coins that are not ready included.</summary>
public sealed record AddressCoins(string Address, long Value, bool Used);
/// <summary>An address of a wallet as an account: its coins to use now, those of a mined block that wait, and payments to it that are not in a block yet.
/// A vault (gem2z...) pays only when it is chosen itself.</summary>
public sealed record Account(string Address, string Name, long Available, long Maturing, long Pending, bool Vault = false)
{
    public long Total => Available + Maturing;
}
public sealed record ChainStatus(int Blocks, int Headers, double Progress, bool Syncing, int Peers, long DiskBytes);
/// <summary>A payment that is ready to sign. <paramref name="Fee"/> is part of what leaves the wallet.</summary>
public sealed record Payment(string Address, long Value, long Fee, IReadOnlyList<TxInput> Inputs, IReadOnlyList<TxOutput> Outputs, bool UsesChange, uint LockTime = 0)
{
    public long Total => Value + Fee;
}
/// <summary>An own GEM payment that waits for a block, as the network has it, so it can be sent again with a higher fee.</summary>
public sealed record GemWaiting(string TxId, string Address, long Value, long Fee, long VSize, IReadOnlyList<TxInput> Inputs, TxOutput To, TxOutput? Change)
{
    /// <summary>What it pays now, in ors per vbyte.</summary>
    public double Rate => Fee / (double)VSize;
}

/// <summary>An open wallet: its addresses and what the node knows about them.</summary>
public sealed class OpenWallet(WalletInfo info)
{
    public WalletInfo Info => info;
    public long Available, Pending, Maturing;
    /// <summary>What the person owns: the coins to use now and the mined ones that wait for their 100 blocks.</summary>
    public long Total => Available + Maturing;
    /// <summary>Blocks until the next mined coins can be used; 0: none wait.</summary>
    public int NextReady(Network net) => Activity.Where(a => a.Maturing).Select(a => Math.Max(1, net.Maturity + 1 - a.Confirmations)).DefaultIfEmpty(0).Min();
    public IReadOnlyList<Activity> Activity = [];
    /// <summary>The addresses with coins and those that the person made, the first address of the wallet always.</summary>
    public IReadOnlyList<Account> Accounts = [];
    /// <summary>What all accounts can pay together: the vault stays closed.</summary>
    public long Together => Available - Accounts.Where(a => a.Vault).Sum(a => a.Available);
    /// <summary>The address of the vault, or empty.</summary>
    public string VaultAddress => Addresses[VaultChain].Count > 0 ? Addresses[VaultChain][0] : "";
    public string? NameOf(string address) => Own.ContainsKey(address) ? info.Accounts.FirstOrDefault(a => a.Address == address)?.Name : null;
    /// <summary>For own payments that pay an own address: the addresses that they came from.</summary>
    internal readonly Dictionary<string, HashSet<string>> Sources = [];
    /// <summary>For the same payments: how much each own address lost or got.</summary>
    internal readonly Dictionary<string, Dictionary<string, long>> Changes = [];
    /// <summary>True while the node looks through old blocks for coins of a restored wallet.</summary>
    public bool Searching = true;
    public string? Problem;
    /// <summary>Address to chain and number. Chain 2 is the vault.</summary>
    internal readonly Dictionary<string, (uint Chain, uint Index)> Own = [];
    internal const int VaultChain = 2;
    internal readonly List<string>[] Addresses = [[], [], []];
    internal bool IsVault(string address) => Own.TryGetValue(address, out var o) && o.Chain == VaultChain;
    public bool Ready { get; internal set; }
    internal int Watching;
    internal Task? Preparing;
    internal readonly HashSet<string> Used = [];
    public bool Watches(string address) => Own.ContainsKey(address);
    /// <summary>The address on all Ethereum type networks, or empty.</summary>
    public string EvmAddress { get; internal set; } = "";
    public string TronAddress { get; internal set; } = "";
    public string SolAddress { get; internal set; } = "";
    /// <summary>The one address that this wallet has on the networks of a kind, or empty.</summary>
    public string AddressOn(string kind) => kind switch { AddressKind.Evm => EvmAddress, AddressKind.Tron => TronAddress, AddressKind.Solana => SolAddress, _ => "" };
    /// <summary>Bitcoin addresses: chain 0 receives, chain 1 takes change.</summary>
    public readonly Dictionary<string, (uint Chain, uint Index)> BtcOwn = [];
    internal readonly List<string>[] BtcAddresses = [[], []];
    public string BtcReceiveAddress => !info.HasBtc ? "" : BtcAddresses[0][info.SingleKey ? 0 : (int)info.Btc.NextReceive];
    /// <summary>Bitcoin that waits for a block.</summary>
    public long BtcPending { get; internal set; }
    /// <summary>When the Bitcoin server may be asked again.</summary>
    public DateTime BtcAgain { get; set; }
    /// <summary>Which old address is next to look at.</summary>
    internal int BtcTurn;
    /// <summary>Of all networks but Bitgem, by coin. Not there while the network has not answered yet.</summary>
    public Dictionary<string, System.Numerics.BigInteger> Coins { get; } = [];
    /// <summary>Networks that answered the last time.</summary>
    public HashSet<string> Online { get; } = [];
    /// <summary>What is wrong with a network, by its name.</summary>
    public Dictionary<string, string> NetProblems { get; } = [];
    /// <summary>The validators that this wallet can have, by their number: made from its secret when they are first needed.</summary>
    internal IReadOnlyList<(string Id, string Payer)>? Validators;
    /// <summary>It never changes: the first account, the owner of the tickets and of the contract account.</summary>
    public string FirstAddress => !info.HasGem ? "" : Addresses[0][0];
    public string ReceiveAddress => !info.HasGem ? "" : Addresses[0][info.SingleKey ? 0 : (int)info.NextReceive];
}

/// <summary>All wallets of the app on top of one node. The node watches addresses; keys stay here.</summary>
public sealed class WalletService(Vault vault, Node node, Network net)
{
    /// <summary>Addresses watched past the last used one. A restore finds coins if fewer than this many in a row are unused.</summary>
    public const int Ahead = 100;
    private const int MaxUnused = 50, MaxInputs = 90, MaxVaultInputs = 33; // nodes pass on 400,000 weight units
    private const long MinChange = 1000;
    private readonly SemaphoreSlim _lock = new(1);
    public List<OpenWallet> Wallets { get; } = [];
    public ChainStatus? Status { get; private set; }

    /// <summary>Make the first addresses. Quick, and works without the node.</summary>
    public OpenWallet Open(WalletInfo info)
    {
        var w = new OpenWallet(info);
        if (info.HasGem)
        {
            Derive(w, 0, (int)info.NextReceive + Ahead);
            Derive(w, 1, (int)info.NextChange + Ahead);
            OpenVault(w);
        }
        else w.Searching = false;
        using (var keys = vault.Keys(info))
        {
            string At(string kind)
            {
                if (info.SingleKey && info.KeyNetwork != kind) return "";
                var key = keys.AccountKey(kind);
                try { return AddressOf(kind, key); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            (w.EvmAddress, w.TronAddress, w.SolAddress) = (At(AddressKind.Evm), At(AddressKind.Tron), At(AddressKind.Solana));
        }
        foreach (var (id, v) in info.Seen) w.Coins[id] = v;
        Wallets.Add(w);
        return w;
    }

    /// <summary>Gives the wallet its vault, as soon as the network has vaults: at the start, or while the app runs.</summary>
    private void OpenVault(OpenWallet w)
    {
        var info = w.Info;
        if (!net.Vaults || info.SingleKey || !info.HasGem || w.Addresses[OpenWallet.VaultChain].Count > 0) return;
        if (!Bech32m.IsVault(info.VaultAddress, net))
        {
            using (var keys = vault.Keys(info)) info.VaultAddress = keys.VaultAddress(0, net);
            try { vault.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // it is made again the next time
        }
        w.Own[info.VaultAddress] = (OpenWallet.VaultChain, 0);
        w.Addresses[OpenWallet.VaultChain].Add(info.VaultAddress);
    }

    private void Derive(OpenWallet w, uint chain, int count)
    {
        if (w.Info.SingleKey) count = chain == 0 ? 1 : 0;
        if (w.Addresses[chain].Count >= count) return;
        using var keys = vault.Keys(w.Info);
        for (var i = (uint)w.Addresses[chain].Count; i < count; i++)
        {
            var a = keys.Address(chain, i, net);
            w.Addresses[chain].Add(a);
            w.Own[a] = (chain, i);
        }
    }

    /// <summary>Load the wallet in the node and watch every address. Safe to repeat after a crash at any point.</summary>
    private async Task PrepareAsync(OpenWallet w, CancellationToken stop)
    {
        var id = w.Info.Id;
        try { await node.CallAsync("loadwallet", null, stop, id); }
        catch (RpcException e) when (e.Code == -35) { } // already loaded
        catch (RpcException e) when (e.Code is -18 or -4)
        {
            // Not there yet, or damaged. It holds no secrets, so make it again.
            var folder = node.WalletFolder(id);
            if (node.Far is null && Directory.Exists(folder)) Directory.Move(folder, $"{folder}.damaged-{DateTime.UtcNow:yyyyMMddHHmmss}");
            await node.CallAsync("createwallet", null, stop, id, true, true);
        }
        var watched = await WatchedAsync(id, stop);
        await WatchAsync(w, watched, stop);
        // After a restore, used addresses near the end mean that there can be more behind them.
        while (true)
        {
            await FindUsedAsync(w, 1_000_000, stop);
            if (w.Own.Count == w.Watching) break;
            await WatchAsync(w, watched, stop);
        }
        w.Ready = true;
        w.Searching = false;
    }

    private async Task<HashSet<string>> WatchedAsync(string id, CancellationToken stop)
    {
        var list = await node.CallAsync("listdescriptors", id, stop);
        return [.. list.GetProperty("descriptors").EnumerateArray().Select(d => d.GetProperty("desc").GetString()!).Where(d => d.StartsWith("addr(")).Select(d => d[5..d.IndexOf(')')])];
    }

    private async Task WatchAsync(OpenWallet w, HashSet<string> watched, CancellationToken stop)
    {
        var missing = w.Own.Keys.Where(a => !watched.Contains(a)).ToList();
        w.Watching = watched.Intersect(w.Own.Keys).Count();
        if (missing.Count == 0) return;
        object since = w.Info.Restored ? 0 : w.Info.Created.AddHours(-3).ToUnixTimeSeconds();
        var answer = await node.CallAsync("importdescriptors", w.Info.Id, stop, (object)missing.Select(a => new { desc = Descriptor(a), timestamp = since }).ToArray());
        foreach (var r in answer.EnumerateArray())
        {
            if (!r.GetProperty("success").GetBoolean()) throw new RpcException(-4, r.GetProperty("error").GetProperty("message").GetString()!);
        }
        watched.UnionWith(missing);
        w.Watching += missing.Count;
    }

    /// <summary>Move past used addresses, and make new ones to watch.</summary>
    private async Task FindUsedAsync(OpenWallet w, int count, CancellationToken stop)
    {
        var list = await node.CallAsync("listtransactions", w.Info.Id, stop, "*", count, 0);
        uint receive = w.Info.NextReceive, change = w.Info.NextChange;
        foreach (var t in list.EnumerateArray())
        {
            if (!t.TryGetProperty("address", out var a) || !w.Own.TryGetValue(a.GetString()!, out var own)) continue;
            w.Used.Add(a.GetString()!);
            if (w.Info.SingleKey || own.Chain == OpenWallet.VaultChain) continue;
            if (own.Chain == 0) receive = Math.Max(receive, own.Index + 1); else change = Math.Max(change, own.Index + 1);
        }
        if (receive != w.Info.NextReceive || change != w.Info.NextChange)
        {
            (w.Info.NextReceive, w.Info.NextChange) = (receive, change);
            Derive(w, 0, (int)receive + Ahead);
            Derive(w, 1, (int)change + Ahead);
            vault.Save();
        }
    }

    /// <summary>Read everything again from the node. Calls do not overlap.</summary>
    /// <summary>The reward of the newest block, without fees, for <see cref="Finality"/>.</summary>
    public long Reward { get; private set; }
    private int _rewardAt = -1;

    public async Task RefreshAsync(CancellationToken stop = default)
    {
        await _lock.WaitAsync(stop);
        try
        {
            var c = await node.CallAsync("getblockchaininfo", null, stop);
            var blocks = c.GetProperty("blocks").GetInt32();
            net.Reached(blocks);
            if (blocks > 0 && blocks != _rewardAt) { Reward = (await node.CallAsync("getblockstats", null, stop, blocks, new[] { "subsidy" })).GetProperty("subsidy").GetInt64(); _rewardAt = blocks; }
            var headers = c.GetProperty("headers").GetInt32();
            Status = new(blocks, headers, c.GetProperty("verificationprogress").GetDouble(), !net.Practice && (c.GetProperty("initialblockdownload").GetBoolean() || headers > blocks),
                (await node.CallAsync("getconnectioncount", null, stop)).GetInt32(), c.GetProperty("size_on_disk").GetInt64());
            foreach (var w in Wallets.Where(w => w.Info.HasGem).ToList())
            {
                try
                {
                    OpenVault(w);
                    if (!w.Ready)
                    {
                        // Looking through all old blocks can take hours. The other wallets do not wait for it.
                        w.Preparing ??= PrepareAsync(w, stop);
                        if (w.Info.Restored && await Task.WhenAny(w.Preparing, Task.Delay(500, stop)) != w.Preparing) continue;
                        try { await w.Preparing; } finally { w.Preparing = null; }
                    }
                    await FindUsedAsync(w, 200, stop);
                    if (w.Own.Count != w.Watching) await WatchAsync(w, await WatchedAsync(w.Info.Id, stop), stop);
                    var b = (await node.CallAsync("getbalances", w.Info.Id, stop)).GetProperty("mine");
                    (w.Available, w.Pending, w.Maturing) = (Gem(b, "trusted"), Gem(b, "untrusted_pending"), Gem(b, "immature"));
                    w.Accounts = await AccountsAsync(w, stop);
                    w.Activity = await ActivityAsync(w, stop);
                    w.Problem = null;
                }
                catch (RpcException e) { w.Problem = e.Message; }
            }
        }
        finally { _lock.Release(); }
    }

    private static long Gem(JsonElement e, string name) => Amount.FromGem(e.GetProperty(name).GetDecimal());

    /// <summary>Reads what is on each address. An address that has coins for the first time gets a name: Account 2, Account 3...</summary>
    private async Task<IReadOnlyList<Account>> AccountsAsync(OpenWallet w, CancellationToken stop)
    {
        async Task<JsonElement> Coins(bool immature) => await node.CallAsync("listunspent", w.Info.Id, stop, 0, 9999999, (object)Array.Empty<string>(), true, new { include_immature_coinbase = immature });
        var coins = new Dictionary<string, (long Ready, long All, long Pending)>();
        foreach (var immature in new[] { false, true })
            foreach (var c in (await Coins(immature)).EnumerateArray())
            {
                if (!c.TryGetProperty("address", out var at) || at.GetString() is not { } a || !w.Own.ContainsKey(a)) continue;
                var (value, v) = (Gem(c, "amount"), coins.GetValueOrDefault(a));
                if (!c.GetProperty("safe").GetBoolean()) { if (!immature) v.Pending += value; }
                else if (immature) v.All += value;
                else v.Ready += value;
                coins[a] = v;
            }
        var known = w.Info.Accounts;
        var first = StakeOwner(w);
        var fresh = coins.Keys.Append(first).Distinct().Where(a => known.All(k => k.Address != a)).OrderBy(a => w.Own[a]).ToList();
        foreach (var a in fresh) known.Add(new() { Address = a, Name = w.IsVault(a) ? VaultName(w) : FreeName(w) });
        if (fresh.Count > 0) vault.Save();
        return [.. known.Where(k => w.Own.ContainsKey(k.Address) && (k.Kept || k.Address == first || coins.ContainsKey(k.Address)))
            .Select(k => { var v = coins.GetValueOrDefault(k.Address); return new Account(k.Address, k.Name, v.Ready, Math.Max(0, v.All - v.Ready), v.Pending, w.IsVault(k.Address)); })];
    }

    private static string VaultName(OpenWallet w)
    {
        for (int n = 1; ; n++) if ((n == 1 ? "Vault" : $"Vault {n}") is var name && w.Info.Accounts.All(a => !a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
    }

    /// <summary>Whether the wallet can have a vault and does not show it yet.</summary>
    public bool CanAddVault(OpenWallet w) => w.VaultAddress.Length > 0 && w.Accounts.All(a => !a.Vault);

    /// <summary>Shows the wallet's vault, also while it is empty. It has one, from the same recovery words.</summary>
    public Account AddVault(OpenWallet w, string name)
    {
        if (!CanAddVault(w)) throw new WalletException("This wallet has no new vault.");
        var known = w.Info.Accounts.FirstOrDefault(a => a.Address == w.VaultAddress);
        name = name.Trim().Length == 0 ? known?.Name ?? VaultName(w) : AccountName(w, name, w.VaultAddress);
        if (known is null) w.Info.Accounts.Add(known = new() { Address = w.VaultAddress });
        (known.Name, known.Kept) = (name, true);
        var account = new Account(w.VaultAddress, name, 0, 0, 0, true);
        w.Accounts = [.. w.Accounts, account];
        vault.Save();
        return account;
    }

    private static string FreeName(OpenWallet w)
    {
        int n = w.Info.Accounts.Count(a => w.Own.ContainsKey(a.Address) && !w.IsVault(a.Address)) + 1;
        while (w.Info.Accounts.Any(a => a.Name.Equals($"Account {n}", StringComparison.OrdinalIgnoreCase))) n++;
        return $"Account {n}";
    }

    /// <summary>Checks the name of an account. An empty one becomes the next free "Account n".</summary>
    private static string AccountName(OpenWallet w, string name, string? address)
    {
        name = name.Trim();
        if (name.Length == 0) return address is null ? FreeName(w) : throw new WalletException("Give the account a name.");
        if (name.Length > 24) throw new WalletException("A name can have at most 24 characters.");
        if (w.Info.Accounts.Any(a => a.Address != address && w.Own.ContainsKey(a.Address) && a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new WalletException($"There is already an account with the name {name}.");
        return name;
    }

    /// <summary>A new address of the wallet, as an account of its own. The recovery words bring it back like every other address.</summary>
    public Account NewAccount(OpenWallet w, string name)
    {
        name = AccountName(w, name, null);
        // One that was shown before and has no name yet is as good as new.
        while (w.Used.Contains(w.ReceiveAddress) || w.Info.Accounts.Any(a => a.Address == w.ReceiveAddress) || w.Info.SingleKey) NextAddress(w);
        var account = new Account(w.ReceiveAddress, name, 0, 0, 0);
        w.Info.Accounts.Add(new() { Address = account.Address, Name = name, Kept = true });
        w.Accounts = [.. w.Accounts, account];
        vault.Save();
        return account;
    }

    public void RenameAccount(OpenWallet w, string address, string name)
    {
        name = AccountName(w, name, address);
        var a = w.Info.Accounts.First(a => a.Address == address);
        (a.Name, a.Kept) = (name, true);
        w.Accounts = [.. w.Accounts.Select(x => x.Address == address ? x with { Name = name } : x)];
        vault.Save();
    }

    /// <summary>The addresses that an own payment took its coins from.</summary>
    private async Task<HashSet<string>> SourcesAsync(OpenWallet w, string txid, CancellationToken stop)
    {
        if (w.Sources.TryGetValue(txid, out var known)) return known;
        async Task<JsonElement> Read(string id) => (await node.CallAsync("gettransaction", w.Info.Id, stop, id, true, true)).GetProperty("decoded");
        var from = new HashSet<string>();
        var before = new Dictionary<string, JsonElement>();
        var change = new Dictionary<string, long>();
        void Count(JsonElement o, int sign)
        {
            if (o.GetProperty("scriptPubKey").TryGetProperty("address", out var at) && at.GetString() is { } own && w.Own.ContainsKey(own)) change[own] = change.GetValueOrDefault(own) + sign * Gem(o, "value");
        }
        var paid = await Read(txid);
        foreach (var o in paid.GetProperty("vout").EnumerateArray()) Count(o, 1);
        foreach (var i in paid.GetProperty("vin").EnumerateArray())
        {
            if (!i.TryGetProperty("txid", out var p)) continue;
            var id = p.GetString()!;
            // The bond's fee money, for one, is not of this wallet's addresses.
            try { if (!before.ContainsKey(id)) before[id] = await Read(id); } catch (RpcException) { continue; }
            var spent = before[id].GetProperty("vout")[i.GetProperty("vout").GetInt32()];
            if (spent.GetProperty("scriptPubKey").TryGetProperty("address", out var a)) from.Add(a.GetString()!);
            Count(spent, -1);
        }
        w.Changes[txid] = change;
        return w.Sources[txid] = from;
    }

    /// <summary>The activity of one account: what it got, and the payments that took coins from it.</summary>
    public async Task<IReadOnlyList<Activity>> ActivityOfAsync(OpenWallet w, string address, CancellationToken stop = default)
    {
        var result = new List<Activity>();
        foreach (var a in w.Activity)
            if (a.Kind != ActivityKind.Sent ? a.Address == address : (await SourcesAsync(w, a.TxId, stop)).Contains(address)) result.Add(a);
        return result;
    }

    /// <summary>What each transaction added to or took from an account, or from the whole wallet, the newest first. Together with the balance now it gives the balance at any time.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset Time, long Value)>> ChangesAsync(OpenWallet w, string? address, CancellationToken stop = default)
    {
        var result = new List<(DateTimeOffset, long)>();
        foreach (var t in w.Activity.Where(a => !a.Failed).GroupBy(a => a.TxId))
        {
            long value;
            if (t.Any(a => a.Kind == ActivityKind.Sent))
            {
                await SourcesAsync(w, t.Key, stop);
                value = address is null ? w.Changes[t.Key].Values.Sum() : w.Changes[t.Key].GetValueOrDefault(address);
            }
            // A payment from somebody else counts from its first block on, like in the balance.
            else value = t.Where(a => a.Confirmations > 0 && (address is null || a.Address == address)).Sum(a => a.Value);
            if (value != 0) result.Add((t.First().Time, value));
        }
        return result;
    }

    private async Task<IReadOnlyList<Activity>> ActivityAsync(OpenWallet w, CancellationToken stop)
    {
        var list = await node.CallAsync("listtransactions", w.Info.Id, stop, "*", 1000, 0);
        // A wallet with one address gets its change back on that address. That is not income.
        var spent = !w.Info.SingleKey ? [] : list.EnumerateArray().Where(t => t.GetProperty("category").GetString() == "send" && t.TryGetProperty("address", out var a) && !w.Own.ContainsKey(a.GetString()!)).Select(t => t.GetProperty("txid").GetString()!).ToHashSet();
        // The same for a payment from one account: what comes back to an address that it came from is change, and so is what goes to an
        // address of chain 1, unless the payment has no other receiver.
        var back = new HashSet<(string, string)>();
        if (!w.Info.SingleKey)
        {
            static string At(JsonElement t) => t.TryGetProperty("address", out var a) ? a.GetString()! : "";
            foreach (var t in list.EnumerateArray().Where(t => t.GetProperty("category").GetString() == "send").GroupBy(t => t.GetProperty("txid").GetString()!))
            {
                var to = t.Select(At).Distinct().ToList();
                bool Second(string a) => w.Own.TryGetValue(a, out var o) && o.Chain == 1;
                if (to.Count < 2 || !to.Any(w.Own.ContainsKey)) continue;
                // Almost every payment: to somebody else, with change on chain 1. Its coins need no look.
                var from = to.All(a => Second(a) || !w.Own.ContainsKey(a)) && !to.All(Second) ? [] : await SourcesAsync(w, t.Key, stop);
                var change = to.Where(a => from.Contains(a) || Second(a)).ToList();
                if (change.Count == to.Count) change = [.. to.Where(from.Contains)];
                if (change.Count == to.Count) continue;
                foreach (var a in change) back.Add((t.Key, a));
            }
        }
        // A payment sent again with a higher fee conflicts with the first one. The first one is the one with the lower fee, or the one not in a block.
        var sends = list.EnumerateArray().Where(t => t.GetProperty("category").GetString() == "send")
            .GroupBy(t => t.GetProperty("txid").GetString()!).ToDictionary(g => g.Key, g => (Confirmations: g.First().GetProperty("confirmations").GetInt32(), Fee: g.First().TryGetProperty("fee", out var f) ? -f.GetDecimal() : 0));
        bool Replaced(JsonElement t, int confirmations)
        {
            var id = t.GetProperty("txid").GetString()!;
            if (_replaced.Contains(id) || t.TryGetProperty("replaced_by_txid", out _)) return true;
            if (!sends.TryGetValue(id, out var me) || !t.TryGetProperty("walletconflicts", out var others)) return false;
            return others.EnumerateArray().Any(o => sends.TryGetValue(o.GetString()!, out var u) && (u.Confirmations > 0 || u.Confirmations == 0 && (confirmations < 0 || u.Fee > me.Fee)));
        }
        var result = new List<Activity>();
        foreach (var t in list.EnumerateArray())
        {
            var address = t.TryGetProperty("address", out var a) ? a.GetString()! : "";
            if (w.Own.ContainsKey(address) && (spent.Contains(t.GetProperty("txid").GetString()!) || back.Contains((t.GetProperty("txid").GetString()!, address)))) continue; // change
            var category = t.GetProperty("category").GetString();
            var confirmations = t.GetProperty("confirmations").GetInt32();
            // Sent again with a higher fee. Should the first one still get into a block, it is shown again.
            if (confirmations <= 0 && Replaced(t, confirmations)) continue;
            var kind = category switch { "send" => ActivityKind.Sent, "receive" => ActivityKind.Received, _ => ActivityKind.Mined };
            result.Add(new(kind, t.GetProperty("txid").GetString()!, address, Math.Abs(Gem(t, "amount")), t.TryGetProperty("fee", out var f) ? Math.Max(0, -Amount.FromGem(f.GetDecimal())) : 0,
                DateTimeOffset.FromUnixTimeSeconds(t.GetProperty("time").GetInt64()).ToLocalTime(), confirmations, category == "immature",
                confirmations < 0 || category == "orphan" || t.TryGetProperty("abandoned", out var ab) && ab.GetBoolean(),
                t.TryGetProperty("blockheight", out var h) ? h.GetInt32() : 0,
                Wallets.FirstOrDefault(o => o != w && o.Own.ContainsKey(address))?.Info.Name ?? (kind == ActivityKind.Sent ? w.NameOf(address) : null)));
        }
        result.Reverse();
        return result;
    }

    /// <summary>A new receiving address. The old ones keep working.</summary>
    public void NextAddress(OpenWallet w)
    {
        if (w.Info.SingleKey) throw new WalletException("A wallet made from a private key always uses the same address.");
        var lastUsed = w.Used.Where(a => w.Own[a].Chain == 0).Select(a => (int)w.Own[a].Index).DefaultIfEmpty(-1).Max();
        if (w.Info.NextReceive - lastUsed > MaxUnused) throw new WalletException($"There are already {MaxUnused} new addresses without a payment. Use one of them first.");
        w.Info.NextReceive++;
        Derive(w, 0, (int)w.Info.NextReceive + Ahead);
        vault.Save();
    }

    /// <summary>The addresses that matter to a person: those with coins first, then the one that is shown now, then the used ones.</summary>
    public async Task<IReadOnlyList<AddressCoins>> AddressesAsync(OpenWallet w)
    {
        var values = new Dictionary<string, long>();
        if (w.Ready)
        {
            var coins = await node.CallAsync("listunspent", w.Info.Id, default, 0, 9999999, (object)Array.Empty<string>(), true, new { include_immature_coinbase = true });
            foreach (var c in coins.EnumerateArray())
            {
                var a = c.GetProperty("address").GetString()!;
                if (w.Own.ContainsKey(a)) values[a] = values.GetValueOrDefault(a) + Gem(c, "amount");
            }
        }
        return [.. values.OrderByDescending(v => v.Value).Select(v => v.Key).Append(w.ReceiveAddress).Concat(w.Used.OrderBy(a => w.Own[a])).Distinct().Select(a => new AddressCoins(a, values.GetValueOrDefault(a), w.Used.Contains(a)))];
    }

    /// <summary>The private key of one address. It opens that address only, not the rest of the wallet.</summary>
    public string PrivateKeyOf(OpenWallet w, string address)
    {
        var (chain, index) = w.Own[address];
        using var keys = vault.Keys(w.Info);
        var seed = chain == OpenWallet.VaultChain ? keys.VaultSeed(index) : keys.Seed(chain, index);
        try { return PrivateKey.Format(seed); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Add a wallet that has one private key.</summary>
    public OpenWallet Import(string name, string color, ReadOnlySpan<byte> key)
    {
        using var keys = new KeyTree(key, true);
        var address = keys.Address(0, 0, net);
        if (Wallets.FirstOrDefault(w => w.Watches(address)) is { } owner) throw new WalletException($"This key belongs to \"{owner.Info.Name}\", which is already here.");
        return Open(vault.Add(name, color, key, true, true));
    }

    /// <summary>The address of a key on the networks of a kind.</summary>
    public static string AddressOf(string kind, ReadOnlySpan<byte> key) => kind switch
    {
        AddressKind.Evm => EvmAddress.FromKey(key),
        AddressKind.Tron => TronAddress.FromKey(key),
        AddressKind.Solana => SolAddress.FromKey(key),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Add a wallet that has one private key of Ethereum type networks, Tron or Solana.</summary>
    public OpenWallet ImportAccount(string name, string color, ReadOnlySpan<byte> key, string kind)
    {
        var address = AddressOf(kind, key);
        if (Wallets.FirstOrDefault(w => w.AddressOn(kind) == address) is { } owner) throw new WalletException($"This key belongs to \"{owner.Info.Name}\", which is already here.");
        return Open(vault.Add(name, color, key, true, true, kind));
    }

    /// <summary>Add a wallet that has one Bitcoin private key.</summary>
    public OpenWallet ImportBtc(string name, string color, ReadOnlySpan<byte> key)
    {
        var address = BtcAddress.FromKey(key, BitcoinService.Net);
        if (Wallets.FirstOrDefault(w => w.BtcOwn.ContainsKey(address)) is { } owner) throw new WalletException($"This key belongs to \"{owner.Info.Name}\", which is already here.");
        return Open(vault.Add(name, color, key, true, true, "btc"));
    }

    /// <summary>The private key of the address on the networks of a kind, as other wallets write it.</summary>
    public string AccountKeyOf(OpenWallet w, string kind)
    {
        using var keys = vault.Keys(w.Info);
        var key = keys.AccountKey(kind);
        try { return kind == AddressKind.Solana ? SolPrivateKey.Format(key) : (kind == AddressKind.Evm ? "0x" : "") + PrivateKey.Format(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>The lowest and highest fee that can be chosen, in ors per vbyte. The network takes 0.1 ors/vB (Node/README.md).</summary>
    public const double MinRate = 0.1, MaxRate = 1000;
    private (DateTime Time, BtcRates Rates, bool Quiet) _rates;

    /// <summary>What payments pay now, in ors per vbyte, from the node's estimates: Fast the next block, Normal 3 blocks, Slow 6 blocks.
    /// Quiet when there are too few payments to estimate; then the fees are fixed (mockup rancangan-fee-gem.html, approved 23 Dec 2026).</summary>
    public async Task<(BtcRates Rates, bool Quiet)> RatesAsync()
    {
        if (DateTime.UtcNow - _rates.Time < TimeSpan.FromMinutes(1)) return (_rates.Rates, _rates.Quiet);
        var floor = Math.Max(MinRate, Gem(await node.CallAsync("getmempoolinfo"), "mempoolminfee") * 1.1 / 1000);
        async Task<double?> At(int blocks) => (await node.CallAsync("estimatesmartfee", blocks)).TryGetProperty("feerate", out var f) ? Amount.FromGem(f.GetDecimal()) / 1000.0 : null;
        var (fast, normal, slow) = (await At(1), await At(3), await At(6));
        double Round(double r) => Math.Ceiling(Math.Clamp(r, floor, MaxRate) * 10) / 10;
        var quiet = fast is null || normal is null || slow is null;
        var rates = quiet ? new BtcRates(Round(1), Round(10), Round(20)) : new BtcRates(Round(Math.Min(slow!.Value, normal!.Value)), Round(normal!.Value), Round(Math.Max(fast!.Value, normal.Value)));
        _rates = (DateTime.UtcNow, rates, quiet);
        return (rates, quiet);
    }

    /// <summary>Checks a fee that the person typed, in ors per vbyte.</summary>
    public static double CheckRate(double rate) => rate < MinRate ? throw new WalletException($"The fee must be at least {MinRate} ors/vB.") : rate > MaxRate ? throw new WalletException($"The fee can be at most {MaxRate} ors/vB.") : rate;

    public async Task<long> FeeRateAsync() // smallest units per 1000 virtual bytes
    {
        long rate = 10_000;
        var e = await node.CallAsync("estimatesmartfee", 6);
        if (e.TryGetProperty("feerate", out var f)) rate = Amount.FromGem(f.GetDecimal());
        var pool = await node.CallAsync("getmempoolinfo");
        rate = Math.Max(rate, Gem(pool, "mempoolminfee") * 11 / 10);
        return Math.Min(rate, 1_000_000);
    }

    /// <summary>Choose coins and the fee. A null value sends everything. The fee is chosen in ors per vbyte; without one the wallet's usual fee is used.
    /// <paramref name="spare"/> is the room, in inputs, that the caller needs for something else. With <paramref name="from"/> only coins of that address are used; without it those of all addresses but the vault. What is left goes back to the address that paid, so no new addresses come up.</summary>
    public async Task<Payment> PlanAsync(OpenWallet w, string address, long? value, double? chosen = null, bool self = false, string? first = null, string? from = null, int spare = 0)
    {
        var (to, toVault) = Bech32m.Read(address, net);
        if (!self && w.Info.SingleKey && w.Watches(address.Trim().ToLowerInvariant())) throw new WalletException("This is the address of this same wallet.");
        if (!self && from is not null && from == address.Trim().ToLowerInvariant()) throw new WalletException("This is the address that pays. Choose another one.");
        if (!w.Ready) throw new WalletException("The wallet is still loading. Try again in a moment.");
        var place = from is null ? "" : $" in {w.NameOf(from) ?? "this account"}";
        var coins = (await node.CallAsync("listunspent", w.Info.Id, default, 0)).EnumerateArray()
            .Where(c => c.GetProperty("safe").GetBoolean() && c.GetProperty("address").GetString()! is var at && w.Own.ContainsKey(at) && (from is null ? !w.IsVault(at) : at == from))
            .Select(c => new TxInput(c.GetProperty("txid").GetString()!, c.GetProperty("vout").GetUInt32(), Gem(c, "amount"), Bech32m.Read(c.GetProperty("address").GetString()!, net) is var key ? key.Hash : [], Vault: key.Vault))
            .OrderByDescending(c => c.Value).ToList();
        // A coin of this address goes in before all others: the network asks for its key.
        if (first is not null && coins.FindIndex(c => c.KeyHash.AsSpan().SequenceEqual(Bech32m.Read(first, net).Hash)) is var own and >= 0) { var coin = coins[own]; coins.RemoveAt(own); coins.Insert(0, coin); }
        var rate = chosen is { } c ? (long)Math.Ceiling(CheckRate(c) * 1000) : await FeeRateAsync();
        // They are all of the vault, or none is.
        var vaults = from is not null && w.IsVault(from);
        var most = vaults ? MaxVaultInputs - spare : MaxInputs;
        long Fee(int inputs, int outputs) => ((vaults ? Transaction.VaultSize(inputs, outputs) : Transaction.VirtualSize(inputs, outputs)) * rate + 999) / 1000;
        if (coins.Count == 0) throw new WalletException(from is null ? "There is nothing to send in this wallet yet." : $"There is nothing to send{place}.");
        if (value is null)
        {
            var all = coins.Take(most).ToList();
            var fee = Fee(all.Count, 1);
            var rest = all.Sum(c => c.Value) - fee;
            if (rest < MinChange) throw new WalletException("The balance is smaller than the network fee.");
            return new(address.Trim(), rest, fee, all, [new(rest, to, Vault: toVault)], false);
        }
        if (value < MinChange) throw new WalletException($"The smallest payment is {Amount.Format(MinChange)} GEM.");
        long sum = 0;
        for (int n = 1; n <= Math.Min(coins.Count, most); n++)
        {
            sum += coins[n - 1].Value;
            if (sum < value + Fee(n, 1)) continue;
            var inputs = coins.Take(n).ToList();
            var change = sum - value.Value - Fee(n, 2);
            if (change < MinChange) return new(address.Trim(), value.Value, sum - value.Value, inputs, [new(value.Value, to, Vault: toVault)], false);
            List<TxOutput> outputs = [new(value.Value, to, Vault: toVault), new(change, inputs[0].KeyHash, Vault: inputs[0].Vault)];
            if (RandomNumberGenerator.GetInt32(2) == 1) outputs.Reverse(); // do not show which output is the change
            return new(address.Trim(), value.Value, Fee(n, 2), inputs, outputs, false);
        }
        if (coins.Count > most && coins.Sum(c => c.Value) > value) throw new WalletException("This payment needs too many small coins at once. Send it in smaller parts.");
        throw new WalletException($"Not enough GEM{place}. With the network fee this needs {Amount.Format(value.Value + Fee(coins.Count, 1))} GEM.");
    }

    /// <summary>Sign and send. Returns the transaction id.</summary>
    public async Task<string> SendAsync(OpenWallet w, Payment p, string note)
    {
        byte[] Sign()
        {
            using var keys = vault.Keys(w.Info);
            return new Transaction(p.Inputs, p.Outputs, null, p.LockTime).Sign(i =>
            {
                var from = i.AddressOn(net);
                if (w.Own.TryGetValue(from, out var own)) return own.Chain == OpenWallet.VaultChain ? keys.VaultSeed(own.Index) : keys.Seed(own.Chain, own.Index);
                return keys.ValidatorSeed(1, (uint)w.Validators!.Select(v => v.Payer).ToList().IndexOf(from));
            });
        }
        // The signatures of a vault take a moment.
        var raw = p.Inputs.Any(i => i.Vault) ? await Task.Run(Sign) : Sign();
        string id;
        try { id = (await node.CallAsync("sendrawtransaction", Convert.ToHexStringLower(raw))).GetString()!; }
        catch (RpcException e) { throw new WalletException($"The network did not accept the payment, and no coins were sent. ({e.Message})"); }
        // From here on the coins are sent. A full disk must not look like a failed payment.
        if (note.Trim().Length > 0) w.Info.Notes[id] = note.Trim();
        if (p.UsesChange) Derive(w, 1, (int)++w.Info.NextChange + Ahead);
        try { vault.Save(); } catch (IOException) { }
        return id;
    }

    // ---------------------------------------------------------------- staking (docs/FINALITY.md)

    /// <summary>The address whose key owns tickets for which no account was chosen: the wallet's first one.</summary>
    public static string StakeOwner(OpenWallet w) => w.Info.SingleKey ? w.ReceiveAddress : w.Addresses[0][0];

    /// <summary>A payment that locks <paramref name="value"/> (whole tickets of 100 GEM) for <paramref name="lockName"/>
    /// (7d, 30d, 3m or 6m), delegated to <paramref name="validator"/>. The GEM stay at the wallet's own key: with <paramref name="account"/> that account pays
    /// and owns the ticket, without it the coins of all accounts are used and the first address owns it.</summary>
    public async Task<Payment> PlanTicketAsync(OpenWallet w, long value, string lockName, string validator, string? account = null)
    {
        if (account is not null && !w.Own.ContainsKey(account)) throw new WalletException("This account does not belong to the open wallet.");
        if (value <= 0 || value % (100 * Amount.Coin) != 0) throw new WalletException("Tickets are whole 100 GEM.");
        var owner = account ?? StakeOwner(w);
        var made = await node.CallAsync("maketicket", value / (decimal)Amount.Coin, lockName, validator, owner, 0);
        // Planned as a payment to the owner of the GEM and the record's fee (about 110 vbytes); the
        // payment's output then becomes the ticket, and the record's fee goes to the miners.
        long extra = (110 * await FeeRateAsync() + 999) / 1000;
        var p = await PlanAsync(w, owner, value + extra, self: true, from: account);
        var ownerKey = Bech32m.Read(owner, net);
        BondCheck.Lock(Convert.FromHexString(made.GetProperty("lock").GetString()!), ownerKey, made.GetProperty("end").GetInt32());
        var ownerHash = ownerKey.Hash;
        int payee = p.Outputs.ToList().FindIndex(o => o.Value == value + extra && o.KeyHash.AsSpan().SequenceEqual(ownerHash));
        List<TxOutput> outputs = [new(value, [], null, Convert.FromHexString(made.GetProperty("lock").GetString()!)), new(0, [], null, Convert.FromHexString(made.GetProperty("record").GetString()!))];
        outputs.AddRange(p.Outputs.Where((_, i) => i != payee));
        return new(owner, value, p.Fee + extra, p.Inputs, outputs, p.UsesChange);
    }

    /// <summary>A ticket of the wallet, from the node's ledger.</summary>
    public sealed record StakeTicket(string Id, long Amount, int Tickets, string Lock, int Height, int End, string Validator, bool Counting, long Reward, string? TxId, uint Vout, byte[] Script, string Owner);

    public async Task<IReadOnlyList<StakeTicket>> TicketsAsync(OpenWallet w)
    {
        var list = new List<StakeTicket>();
        // Every address that ever had GEM can own tickets, also one whose GEM are all locked now.
        foreach (var owner in w.Used.Concat(w.Info.Accounts.Select(a => a.Address)).Append(StakeOwner(w)).Append(w.VaultAddress).Where(w.Own.ContainsKey).Distinct().OrderBy(a => w.Own[a]).ToList())
        foreach (var t in (await node.CallAsync("listtickets", owner)).EnumerateArray())
            list.Add(new(t.GetProperty("id").GetString()!, Gem(t, "amount"), t.GetProperty("tickets").GetInt32(), t.GetProperty("lock").GetString()!,
                t.GetProperty("height").GetInt32(), t.GetProperty("end").GetInt32(), t.GetProperty("validator").GetString()!,
                t.GetProperty("counting").GetBoolean(), Gem(t, "reward"),
                t.TryGetProperty("txid", out var id) ? id.GetString() : null, t.TryGetProperty("vout", out var v) ? v.GetUInt32() : 0,
                Convert.FromHexString(t.GetProperty("script").GetString()!), owner));
        return list;
    }

    /// <summary>A payment that takes a ticket's GEM and its reward back to the owner's address, once its lock has ended
    /// (<paramref name="height"/>, the newest block, at or past its end). The reward is added to the output: the network allows it.</summary>
    public async Task<Payment> PlanUnlockAsync(OpenWallet w, StakeTicket t, int height)
    {
        if (t.TxId is null) throw new WalletException("The node could not find this ticket's transaction.");
        if (height < t.End) throw new WalletException($"This ticket is locked until block {t.End}.");
        var owner = t.Owner;
        var (ownerHash, closed) = Bech32m.Read(owner, net);
        // One input with the script in its witness (about 12 vbytes more than an ordinary one), one output.
        long fee = (((closed ? Transaction.VaultSize(1, 1) : Transaction.VirtualSize(1, 1)) + 12) * await FeeRateAsync() + 999) / 1000;
        long value = t.Amount + t.Reward - fee;
        if (value <= MinChange) throw new WalletException("This ticket is too small to pay the network fee.");
        return new(owner, value, fee, [new TxInput(t.TxId, t.Vout, t.Amount, ownerHash, t.Script, closed)], [new(value, ownerHash, Vault: closed)], false, (uint)height);
    }

    // ---------------------------------------------------------------- the wallet's validator (docs/FINALITY.md 12)

    /// <summary>A key that signed two blocks at once is lost for good; the wallet then has this many in all.</summary>
    private const int ValidatorNumbers = 4;

    /// <summary>The wallet's validator: its bond is in a block. <paramref name="Info"/> is the node's answer about it.</summary>
    public sealed record OwnValidator(uint Number, string Id, string Payer, string Owner, JsonElement Info);

    private async Task<IReadOnlyList<(string Id, string Payer)>> ValidatorsAsync(OpenWallet w) => w.Validators ??= await Task.Run(() =>
    {
        using var keys = vault.Keys(w.Info);
        var list = new List<(string, string)>();
        for (uint n = 0; n < ValidatorNumbers; n++)
        {
            byte[] sign = keys.ValidatorSeed(0, n), pay = keys.ValidatorSeed(1, n);
            list.Add((Convert.ToHexStringLower(SHA256.HashData(Mldsa.PublicKey(sign)).Reverse().ToArray()), Bech32m.Encode(net.Hrp, SHA256.HashData(Mldsa.PublicKey(pay)))));
            CryptographicOperations.ZeroMemory(sign);
            CryptographicOperations.ZeroMemory(pay);
        }
        return list;
    });

    /// <summary>The wallet's validator, or null. It is found again after a restore from the recovery words.</summary>
    public async Task<OwnValidator?> ValidatorAsync(OpenWallet w)
    {
        var all = await ValidatorsAsync(w);
        for (int n = 0; n < all.Count; n++)
            if (await node.CallAsync("getvalidator", all[n].Id) is var v && v.TryGetProperty("owner", out var owner)) return new((uint)n, all[n].Id, all[n].Payer, owner.GetString()!, v);
        return null;
    }

    /// <summary>True while a new bond waits for its block.</summary>
    public async Task<bool> BondWaitsAsync(OpenWallet w)
    {
        foreach (var v in await ValidatorsAsync(w)) if (await ValidatorService.WaitsAsync(node.CallAsync, v.Payer)) return true;
        return false;
    }

    /// <summary>The payment that makes the wallet a validator: the GEM locked for the wallet's own address <paramref name="owner"/>, the
    /// record of the validator's key, its name, and the GEM for the fees of signing. Also gives the number of the key.</summary>
    /// <summary>The network takes a bond only with a coin of the validator address in the same payment, so that nobody can use the address
    /// of somebody else. An address without a coin gets a little first; the fee of that is in the plan.</summary>
    public async Task<uint> BondAsync(OpenWallet w, ValidatorRequest r, string note)
    {
        var owner = r.Address;
        var (plan, number) = await PlanBondAsync(w, r);
        if (!Signs(plan, owner))
        {
            await SendAsync(w, await PlanAsync(w, owner, Amount.Coin / 100, self: true), "Stake: a little GEM for the validator address");
            (plan, number) = await PlanBondAsync(w, r);
            if (!Signs(plan, owner)) throw new WalletException("The validator address has no GEM yet. Try again in a moment.");
        }
        await SendAsync(w, plan, note);
        return number;
    }
    public bool Signs(Payment plan, string owner) => plan.Inputs.Any(i => i.KeyHash.AsSpan().SequenceEqual(Bech32m.Read(owner, net).Hash));

    public async Task<(Payment Plan, uint Number)> PlanBondAsync(OpenWallet w, ValidatorRequest r)
    {
        var (owner, name) = (r.Address, r.Name);
        try { Bech32m.Read(r.RewardTo, net); } catch (WalletException e) { throw new WalletException("Reward address: " + e.Message); }
        if (!w.Own.ContainsKey(owner)) throw new WalletException("The validator address must be one of this wallet's own: only its key can redeem the bond.");
        if ((ValidatorService.NameProblem(name) ?? ValidatorService.GemProblem(r.Gem)) is { } wrong) throw new WalletException(wrong);
        if (await ValidatorAsync(w) is not null) throw new WalletException("This wallet is a validator already.");
        if (await BondWaitsAsync(w)) throw new WalletException("The last bond of this wallet is still waiting for a block.");
        var all = await ValidatorsAsync(w);
        for (uint n = 0; n < all.Count; n++)
        {
            var seed = SeedOf(w, 0, n);
            JsonElement made;
            try { made = await node.CallAsync("makebond", (decimal)r.Gem, r.Commission, owner, seed, r.Days, 0, r.Renew, r.RewardTo); }
            catch (RpcException e) when (e.Message.Contains("never have a bond again") && n + 1 < all.Count) { continue; }
            byte[] Script(JsonElement m, string part) => Convert.FromHexString(m.GetProperty(part).GetString()!);
            List<TxOutput> outputs = [new(r.Bond, [], null, Script(made, "lock")), new(0, [], null, Script(made, "record"))];
            var key = Mldsa.PublicKey(Convert.FromHexString(seed));
            BondCheck.Lock(outputs[0].Raw!, Bech32m.Read(owner, net));
            BondCheck.Bond(outputs[1].Raw!, r, Bech32m.Read(owner, net), Bech32m.Read(r.RewardTo, net), key);
            if (name.Length > 0)
            {
                outputs.Add(new(0, [], null, Script(await node.CallAsync("makename", seed, name), "record")));
                BondCheck.NameOf(outputs[2].Raw!, name, key);
            }
            outputs.Add(new(ValidatorService.FeeMoney, Bech32m.Decode(all[(int)n].Payer, net)));
            // Planned as one payment to the owner, like a ticket; the other outputs then take its place.
            long bytes = outputs.Sum(o => (o.Raw?.Length ?? 34) + 11L), extra = (bytes * await FeeRateAsync() + 999) / 1000, value = outputs.Sum(o => o.Value);
            // The bond of a vault is paid by the vault alone. Its records take the room of three inputs.
            var p = await PlanAsync(w, owner, value + extra, self: true, first: owner, from: w.IsVault(owner) ? owner : null, spare: 3);
            var hash = Bech32m.Read(owner, net).Hash;
            int payee = p.Outputs.ToList().FindIndex(o => o.Value == value + extra && o.KeyHash.AsSpan().SequenceEqual(hash));
            outputs.AddRange(p.Outputs.Where((_, i) => i != payee));
            return (new(owner, value, p.Fee + extra, p.Inputs, outputs, p.UsesChange), n);
        }
        throw new WalletException("This wallet cannot be a validator any more. Make a new wallet for it.");
    }

    private string SeedOf(OpenWallet w, uint role, uint number)
    {
        using var keys = vault.Keys(w.Info);
        var seed = keys.ValidatorSeed(role, number);
        try { return Convert.ToHexStringLower(seed); } finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Writes the file with the validator's two keys for a Miner. They cannot move the bond or anything else of the wallet.</summary>
    /// <param name="fresh">The bond was sent just now, so no other computer can have signed with the key.</param>
    public void GiveValidatorKey(OpenWallet w, uint number, string owner, string file, bool fresh) => ValidatorKeys.Give(file, net, SeedOf(w, 0, number), SeedOf(w, 1, number), owner, !fresh);

    /// <summary>Sends an order for the wallet's bond: redeem, renew or stoprenewing. The network takes it from a payment that spends
    /// GEM of the bond's owner, so that address first gets a little when it has none.</summary>
    public async Task OrderBondAsync(OpenWallet w, OwnValidator v, string order, string note)
    {
        if (!w.Own.ContainsKey(v.Owner)) throw new WalletException("The bond belongs to an address that this wallet does not have.");
        var record = Convert.FromHexString((await node.CallAsync("makebondorder", v.Id, order)).GetProperty("record").GetString()!);
        BondCheck.OrderOf(record, v.Id, order);
        var (hash, closed) = Bech32m.Read(v.Owner, net);
        long fee = (((closed ? Transaction.VaultSize(1, 1) : Transaction.VirtualSize(1, 1)) + record.Length + 11) * await FeeRateAsync() + 999) / 1000;
        TxInput? coin = (await node.CallAsync("listunspent", w.Info.Id, default, 0, 9999999, (object)new[] { v.Owner })).EnumerateArray()
            .Where(c => c.GetProperty("safe").GetBoolean())
            .Select(c => new TxInput(c.GetProperty("txid").GetString()!, c.GetProperty("vout").GetUInt32(), Gem(c, "amount"), hash, Vault: closed))
            .Where(c => c.Value >= fee + MinChange).OrderBy(c => c.Value).FirstOrDefault();
        if (coin is null)
        {
            var p = await PlanAsync(w, v.Owner, Math.Max(Amount.Coin / 100, 4 * fee), self: true);
            var id = await SendAsync(w, p, "Stake: a little GEM for the bond's address");
            int at = p.Outputs.ToList().FindIndex(o => o.Value == p.Value && o.KeyHash.AsSpan().SequenceEqual(hash));
            coin = new(id, (uint)at, p.Value, hash, Vault: closed);
        }
        await SendAsync(w, new(v.Owner, coin.Value - fee, fee, [coin], [new(0, [], null, record), new(coin.Value - fee, hash, Vault: closed)], false), note);
    }

    /// <summary>The payment that adds whole GEM to the wallet's bond: the old bond and other coins go into a new one.</summary>
    public async Task<Payment> PlanBondAddAsync(OpenWallet w, OwnValidator v, int gem)
    {
        if (ValidatorService.AddProblem(gem) is { } wrong) throw new WalletException(wrong);
        if (!w.Own.ContainsKey(v.Owner)) throw new WalletException("The bond belongs to an address that this wallet does not have.");
        if (!v.Info.TryGetProperty("txid", out var txid)) throw new WalletException("The node could not find the bond's transaction.");
        var vout = v.Info.GetProperty("vout").GetUInt32();
        // Spent by a payment that waits: the last addition is not in a block yet.
        if ((await node.CallAsync("gettxout", txid.GetString(), vout, true)).ValueKind == JsonValueKind.Null) throw new WalletException("The last change of this bond is still waiting for a block. Try again after the next one.");
        JsonElement made;
        try { made = await node.CallAsync("makebondadd", v.Id, (decimal)gem, 0); }
        catch (RpcException e) when (e.Code == -32601) { throw new WalletException("The running Bitgem node is an older version. Update Bitgem Wallet too, or close it."); }
        byte[] Script(string part) => Convert.FromHexString(made.GetProperty(part).GetString()!);
        var record = Script("record");
        var (owner, closed) = Bech32m.Read(v.Owner, net);
        BondCheck.Lock(Script("lock"), (owner, closed));
        BondCheck.AddTo(record, v.Id);
        long add = gem * Amount.Coin, bytes = (closed ? Transaction.VaultSize(2, 1) - Transaction.VaultSize(1, 1) : Transaction.VirtualSize(2, 1) - Transaction.VirtualSize(1, 1)) + 12 + 43 + record.Length + 11;
        long extra = (bytes * await FeeRateAsync() + 999) / 1000;
        // Planned as one payment to the owner; the new bond then takes its place.
        var p = await PlanAsync(w, v.Owner, add + extra, self: true, from: closed ? v.Owner : null, spare: 1);
        int payee = p.Outputs.ToList().FindIndex(o => o.Value == add + extra && o.KeyHash.AsSpan().SequenceEqual(owner));
        TxInput bond = new(txid.GetString()!, vout, Gem(v.Info, "bond"), owner, Convert.FromHexString(v.Info.GetProperty("script").GetString()!), closed);
        List<TxOutput> outputs = [new(bond.Value + add, [], null, Script("lock")), new(0, [], null, record), .. p.Outputs.Where((_, i) => i != payee)];
        return new(v.Owner, add, p.Fee + extra, [bond, .. p.Inputs], outputs, p.UsesChange);
    }

    /// <summary>A payment that brings the free bond, its reward and the rest of the fee money back to the bond's address.</summary>
    public async Task<Payment> PlanBondBackAsync(OpenWallet w, OwnValidator v)
    {
        if (!w.Own.ContainsKey(v.Owner)) throw new WalletException("The bond belongs to an address that this wallet does not have.");
        var height = (await node.CallAsync("getblockcount")).GetInt32();
        if (!v.Info.TryGetProperty("spendfrom", out var from)) throw new WalletException("Redeem the bond first.");
        if (height < from.GetInt32()) throw new WalletException($"The bond is free from block {from.GetInt32():N0}.");
        if (!v.Info.TryGetProperty("txid", out var txid)) throw new WalletException("The node could not find the bond's transaction.");
        var (owner, closed) = Bech32m.Read(v.Owner, net);
        var payer = Bech32m.Decode(v.Payer, net);
        List<TxInput> ins = [new(txid.GetString()!, v.Info.GetProperty("vout").GetUInt32(), Gem(v.Info, "bond"), owner, Convert.FromHexString(v.Info.GetProperty("script").GetString()!), closed)];
        var rest = await node.CallAsync("scantxoutset", "start", new[] { $"addr({v.Payer})" });
        ins.AddRange(rest.GetProperty("unspents").EnumerateArray().Where(u => !u.GetProperty("coinbase").GetBoolean())
            .Select(u => new TxInput(u.GetProperty("txid").GetString()!, u.GetProperty("vout").GetUInt32(), Gem(u, "amount"), payer)).OrderByDescending(c => c.Value).Take(MaxInputs - 1));
        long fee = ((Transaction.VirtualSize(ins, 1) + 12) * await FeeRateAsync() + 999) / 1000;
        long value = ins.Sum(i => i.Value) + Gem(v.Info, "reward") - Gem(v.Info, "penalty") - fee;
        return new(v.Owner, value, fee, ins, [new(value, owner, Vault: closed)], false, (uint)height);
    }

    // ---------------------------------------------------------------- speed up (replace by fee)

    /// <summary>Payments that were sent again with a higher fee. The node marks them too; this covers the moment before it does.</summary>
    private readonly HashSet<string> _replaced = [];

    /// <summary>An own payment that waits for a block and can be sent again with a higher fee, or null.
    /// Every payment of this wallet allows that (sequence 0xfffffffd). It needs one payee and at most one change.</summary>
    public async Task<GemWaiting?> WaitingAsync(OpenWallet w, string txid)
    {
        if (_replaced.Contains(txid)) return null;
        try
        {
            var t = await node.CallAsync("gettransaction", w.Info.Id, default, txid, true, true);
            if (t.GetProperty("confirmations").GetInt32() != 0 || t.TryGetProperty("replaced_by_txid", out _)) return null;
            await node.CallAsync("getmempoolentry", txid); // not there any more: nothing to speed up
            var d = t.GetProperty("decoded");
            var inputs = new List<TxInput>();
            foreach (var i in d.GetProperty("vin").EnumerateArray())
            {
                var (id, n) = (i.GetProperty("txid").GetString()!, i.GetProperty("vout").GetInt32());
                var prev = (await node.CallAsync("gettransaction", w.Info.Id, default, id, true, true)).GetProperty("decoded").GetProperty("vout")[n];
                var address = prev.GetProperty("scriptPubKey").TryGetProperty("address", out var a) ? a.GetString()! : "";
                if (!w.Own.ContainsKey(address)) return null;
                var (hash, closed) = Bech32m.Read(address, net);
                inputs.Add(new(id, (uint)n, Gem(prev, "value"), hash, Vault: closed));
            }
            TxOutput? to = null, change = null;
            string payee = "";
            foreach (var o in d.GetProperty("vout").EnumerateArray())
            {
                var address = o.GetProperty("scriptPubKey").TryGetProperty("address", out var a) ? a.GetString()! : "";
                if (address.Length == 0) return null;
                var (toHash, toVault) = Bech32m.Read(address, net);
                var output = new TxOutput(Gem(o, "value"), toHash, Vault: toVault);
                if (w.Own.TryGetValue(address, out var own) && (own.Chain == 1 || inputs.Any(i => i.KeyHash.AsSpan().SequenceEqual(output.KeyHash)))) { if (change is not null) return null; change = output; }
                else { if (to is not null) return null; (to, payee) = (output, address); }
            }
            if (to is null) return null;
            var outputs = change is null ? 1 : 2;
            return new(txid, payee, to.Value, inputs.Sum(i => i.Value) - to.Value - (change?.Value ?? 0), Transaction.VirtualSize(inputs, outputs), inputs, to, change);
        }
        catch (RpcException) { return null; }
    }

    /// <summary>The same payment, same amount to the same address, with a higher fee taken from its change. The fee is in ors per vbyte.</summary>
    public async Task<Payment> PlanSpeedUpAsync(GemWaiting t, double rate)
    {
        rate = CheckRate(rate);
        if (rate <= t.Rate) throw new WalletException($"The new fee must be higher than now ({t.Rate:0.#} ors/vB).");
        if (t.Change is not { } change) throw new WalletException("This payment has no change to pay a higher fee from. It sent everything.");
        var size = Transaction.VirtualSize(t.Inputs, 2);
        // The network wants the new fee higher than the old one by its step for each vbyte (0.1 ors/vB on the test network).
        var step = Gem(await node.CallAsync("getmempoolinfo"), "incrementalrelayfee");
        var fee = Math.Max((long)Math.Ceiling(size * rate), t.Fee + (size * step + 999) / 1000);
        var left = change.Value - (fee - t.Fee);
        if (left < 0) throw new WalletException($"The change of this payment is too small for this fee. The highest possible is about {Math.Floor((t.Fee + change.Value) / (double)size * 10) / 10:0.#} ors/vB.");
        if (left < MinChange) return new(t.Address, t.Value, t.Fee + change.Value, t.Inputs, [t.To], false);
        List<TxOutput> outputs = [t.To, change with { Value = left }];
        if (RandomNumberGenerator.GetInt32(2) == 1) outputs.Reverse(); // do not show which output is the change
        return new(t.Address, t.Value, fee, t.Inputs, outputs, false);
    }

    /// <summary>Sign and send the faster payment. The network drops the first one, so it is never paid twice. Returns the new transaction id.</summary>
    public async Task<string> SpeedUpAsync(OpenWallet w, GemWaiting old, Payment p)
    {
        if (await WaitingAsync(w, old.TxId) is null) throw new WalletException("This payment got into a block meanwhile, or was replaced. Nothing was sent.");
        string id;
        try { id = await SendAsync(w, p, ""); }
        catch (WalletException e) { throw new WalletException("The network did not take the faster payment. The first one still waits. " + e.Message[(e.Message.IndexOf('(') is var i and >= 0 ? i : 0)..]); }
        _replaced.Add(old.TxId);
        if (w.Info.Notes.Remove(old.TxId, out var note)) { w.Info.Notes[id] = note; try { vault.Save(); } catch (IOException) { } }
        return id;
    }

    /// <summary>Practice network only: mine blocks to an address.</summary>
    public async Task MineAsync(int blocks, string address)
    {
        if (!net.Practice) throw new InvalidOperationException();
        await node.CallAsync("generatetoaddress", blocks, address);
    }

    /// <summary>Practice network only: put waiting payments in a block that pays nobody.</summary>
    public async Task ConfirmWaitingAsync()
    {
        if (!net.Practice || (await node.CallAsync("getmempoolinfo")).GetProperty("size").GetInt32() == 0) return;
        await MineAsync(1, Bech32m.Encode(net.Hrp, RandomNumberGenerator.GetBytes(32)));
    }

    public async Task RenameAsync(OpenWallet w, string name) { w.Info.Name = vault.CheckName(name); await Task.Run(vault.Save); }

    /// <summary>addr(...) with the descriptor checksum, see src/script/descriptor.cpp.</summary>
    public static string Descriptor(string address)
    {
        const string Input = "0123456789()[],'/*abcdefgh@:$%{}IJKLMNOPQRSTUVWXYZ&+-.;<=>?!^_|~ijklmnopqrstuvwxyzABCDEFGH`#\"\\ ";
        const string Check = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
        var s = $"addr({address})";
        ulong c = 1;
        void Poly(int v)
        {
            var c0 = c >> 35;
            c = (c & 0x7ffffffff) << 5 ^ (ulong)v;
            if ((c0 & 1) != 0) c ^= 0xf5dee51989;
            if ((c0 & 2) != 0) c ^= 0xa9fdca3312;
            if ((c0 & 4) != 0) c ^= 0x1bab10e32d;
            if ((c0 & 8) != 0) c ^= 0x3706b1677a;
            if ((c0 & 16) != 0) c ^= 0x644d626ffd;
        }
        int cls = 0, count = 0;
        foreach (var ch in s)
        {
            int pos = Input.IndexOf(ch);
            Poly(pos & 31);
            cls = cls * 3 + (pos >> 5);
            if (++count == 3) { Poly(cls); cls = count = 0; }
        }
        if (count > 0) Poly(cls);
        for (int i = 0; i < 8; i++) Poly(0);
        c ^= 1;
        return s + "#" + string.Concat(Enumerable.Range(0, 8).Select(i => Check[(int)(c >> 5 * (7 - i) & 31)]));
    }
}
