// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bitgem.Wallet;

/// <summary>A call to the node: method and parameters.</summary>
public delegate Task<JsonElement> NodeCall(string method, params object?[] args);

/// <summary>What the Miner asks a wallet: lock the bond of a validator from this address, the validator address.</summary>
/// <param name="Reward">Gets the reward every day; empty for the validator address.</param>
/// <param name="Gem">Whole GEM to lock.</param>
public sealed record ValidatorRequest(string Address, int Days, int Commission, bool Renew, string Name, DateTime Time, string Reward = "", int Gem = ValidatorService.MinGem)
{
    public long Bond => Gem * Amount.Coin;
    public string RewardTo => Reward.Length > 0 ? Reward : Address;
}

/// <summary>The file with the validator's key that a wallet leaves for Bitgem Miner on the same computer, in the wallet's folder of the
/// network. Recovery words never go this way.</summary>
public static class ValidatorHandover
{
    public static string KeyFile(string folder) => Path.Combine(folder, "validator-key.json");

}

/// <summary>The keys of a validator (docs/FINALITY.md) in validator.json, and the heights it has signed. One key signs the
/// checkpoints, the other pays the small fees. Both come from the wallet that owns the bond; only a validator made with
/// bitgem-validator has keys of its own, and there the second one owns the bond too. The seeds are never shown.</summary>
public sealed class ValidatorKeys
{
    private readonly string _file;
    private readonly JsonObject _o;
    private readonly Network _net;
    private readonly byte[] _payerHash;

    private ValidatorKeys(string file, JsonObject o, Network net)
    {
        (_file, _o, _net) = (file, o, net);
        _payerHash = SHA256.HashData(Mldsa.PublicKey(PayerSeed));
        Address = Bech32m.Encode(net.Hrp, _payerHash);
        Id = Convert.ToHexStringLower(SHA256.HashData(Mldsa.PublicKey(Convert.FromHexString(Seed))).Reverse().ToArray());
    }

    /// <summary>New keys. A file that exists is never replaced.</summary>
    public static ValidatorKeys Create(string file, Network net)
    {
        if (File.Exists(file)) throw new WalletException($"{file} already exists. It is never replaced.");
        var o = new JsonObject { ["network"] = net.Chain, ["validator"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), ["payer"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), ["signed"] = new JsonObject() };
        Write(file, o);
        return Load(file, net);
    }

    /// <summary>The key file that the Wallet gives to a Miner.</summary>
    /// <param name="restored">The key may already be in use elsewhere, so the Miner watches first.</param>
    public static ValidatorKeys Give(string file, Network net, string validator, string payer, string owner, bool restored)
    {
        var o = new JsonObject { ["network"] = net.Chain, ["owner"] = owner, ["validator"] = validator, ["payer"] = payer, ["signed"] = new JsonObject() };
        if (restored) o["restored"] = true;
        Write(file, o);
        return Load(file, net);
    }

    public static ValidatorKeys Load(string file, Network net)
    {
        if (!File.Exists(file)) throw new WalletException($"No {file}. Make it with: bitgem-validator init");
        try
        {
            var o = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new WalletException($"{file} is not a validator file.");
            if ((string?)o["network"] != net.Chain) throw new WalletException($"This validator file belongs to the {o["network"]} network.");
            if (((string?)o["validator"])?.Length != 64 || ((string?)o["payer"])?.Length != 64 || o["signed"] is not JsonObject) throw new WalletException("This is not a whole validator file.");
            return new(file, o, net);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) { throw new WalletException("This is not a validator file."); }
    }

    /// <summary>Puts a key file in place. Unless it comes straight from the Wallet with a new bond, it does not sign
    /// until <see cref="WatchFrom"/> shows that no other computer signs with it.</summary>
    public static ValidatorKeys Restore(string backup, string file, Network net, bool fresh = false)
    {
        Load(backup, net);
        if (File.Exists(file)) throw new WalletException("This computer already has a validator key. It is never replaced.");
        var o = JsonNode.Parse(File.ReadAllText(backup))!.AsObject();
        if (!fresh) o["restored"] = true;
        o.Remove("watch");
        Write(file, o);
        return Load(file, net);
    }

    /// <summary>A copy of the keys for a safe place.</summary>
    public void Backup(string to)
    {
        if (Path.GetFullPath(to).Equals(Path.GetFullPath(_file), StringComparison.OrdinalIgnoreCase)) throw new WalletException("Choose another place for the copy.");
        Write(to, _o);
        if (Load(to, _net).Id != Id) throw new WalletException("The copy could not be read back. Try another place.");
    }

    private static void Write(string file, JsonObject o)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var tmp = file + ".new";
        // Only this user may read the keys, from the first byte on.
        var how = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var f = new FileStream(tmp, how))
        {
            f.Write(System.Text.Encoding.UTF8.GetBytes(o.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            f.Flush(true);
        }
        File.Move(tmp, file, true);
    }

    private void Save() { lock (_o) Write(_file, _o); }

    public string Seed => (string)_o["validator"]!;
    private byte[] PayerSeed => Convert.FromHexString((string)_o["payer"]!);
    /// <summary>The validator's id: tickets name it.</summary>
    public string Id { get; }
    /// <summary>Where the GEM for the small fees are.</summary>
    public string Address { get; }
    /// <summary>The wallet address that owns the bond, or null for a validator with keys of its own.</summary>
    public string? Owner => (string?)_o["owner"];

    public bool Paused { get => (bool?)_o["paused"] ?? false; set { _o["paused"] = value; Save(); } }
    /// <summary>From a backup, and not yet known to be the only computer with this key.</summary>
    public bool Restored => (bool?)_o["restored"] ?? false;
    /// <summary>Height and count of signed checkpoints when the watch over a restored key began.</summary>
    public (int Height, long Signed)? WatchFrom
    {
        get => _o["watch"] is JsonArray a ? ((int)a[0]!, (long)a[1]!) : null;
        set { if (value is { } v) _o["watch"] = new JsonArray(v.Height, v.Signed); else _o.Remove("watch"); Save(); }
    }
    public void WatchDone() { _o.Remove("watch"); _o.Remove("restored"); Save(); }

    public string? Signed(int height) => (string?)_o["signed"]![height.ToString(CultureInfo.InvariantCulture)];
    public void Remember(int height, string hash)
    {
        var s = _o["signed"]!.AsObject();
        s[height.ToString(CultureInfo.InvariantCulture)] = hash;
        // Old checkpoints can no longer be signed again; keep one week of them.
        foreach (var k in s.Select(p => p.Key).Where(k => int.Parse(k, CultureInfo.InvariantCulture) < height - 2016).ToList()) s.Remove(k);
        Save();
    }

    private async Task<List<TxInput>> CoinsAsync(NodeCall node)
    {
        var s = await node("scantxoutset", "start", new[] { $"addr({Address})" });
        var tip = (await node("getblockcount")).GetInt32();
        return [.. s.GetProperty("unspents").EnumerateArray()
            .Where(u => !u.GetProperty("coinbase").GetBoolean() || u.GetProperty("height").GetInt32() <= tip - _net.Maturity)
            .Select(u => new TxInput(u.GetProperty("txid").GetString()!, u.GetProperty("vout").GetUInt32(), Ors(u.GetProperty("amount")), _payerHash))
            .OrderByDescending(c => c.Value)];
    }
    public async Task<long> BalanceAsync(NodeCall node) => (await CoinsAsync(node)).Sum(c => c.Value);

    /// <summary>Ors per 1,000 vbytes.</summary>
    private static async Task<long> RateAsync(NodeCall node) => Math.Max(1000L, Ors((await node("getmempoolinfo")).GetProperty("mempoolminfee"))) * 2;

    /// <summary>Pays <paramref name="value"/> into the first script and 0 GEM into the others, the change back to the own address.</summary>
    public async Task<string> PayAsync(NodeCall node, long value, params byte[][] scripts)
    {
        var coins = await CoinsAsync(node);
        var rate = await RateAsync(node);
        long extra = scripts.Sum(s => s.Length + 9L);
        for (int n = 1; n <= Math.Min(coins.Count, 50); n++)
        {
            var ins = coins.Take(n).ToList();
            long fee = (Transaction.VirtualSize(n, 1) + extra) * rate / 1000 + 1;
            long change = ins.Sum(c => c.Value) - value - fee;
            if (change < 10_000) continue;
            List<TxOutput> outs = [.. scripts.Select((s, i) => new TxOutput(i == 0 ? value : 0, [], null, s)), new(change, _payerHash)];
            return await SendAsync(node, new Transaction(ins, outs));
        }
        throw new WalletException($"Not enough GEM at {Address} for this and its fee.");
    }

    /// <summary>The bond with its reward, and what is left at the own address, to another address. <paramref name="v"/> is the
    /// answer of getvalidator; the bond's end must have come.</summary>
    public async Task<(string TxId, long Value)> TakeBackAsync(NodeCall node, JsonElement v, string to)
    {
        var height = (await node("getblockcount")).GetInt32();
        if (!v.TryGetProperty("spendfrom", out var from)) throw new WalletException("Redeem the bond first.");
        if (height < from.GetInt32()) throw new WalletException($"The bond is free from block {from.GetInt32():N0}.");
        if (!v.TryGetProperty("txid", out var txid)) throw new WalletException("The node could not find the bond's transaction.");
        var (target, closed) = Bech32m.Read(to, _net);
        var bond = new TxInput(txid.GetString()!, v.GetProperty("vout").GetUInt32(), Ors(v.GetProperty("bond")), _payerHash, Convert.FromHexString(v.GetProperty("script").GetString()!));
        List<TxInput> ins = [bond, .. (await CoinsAsync(node)).Take(49)];
        long fee = (Transaction.VirtualSize(ins.Count, 1) + 12) * await RateAsync(node) / 1000 + 1;
        long value = ins.Sum(i => i.Value) + Ors(v.GetProperty("reward")) - Ors(v.GetProperty("penalty")) - fee;
        return (await SendAsync(node, new Transaction(ins, [new(value, target, Vault: closed)], null, (uint)height)), value);
    }

    private async Task<string> SendAsync(NodeCall node, Transaction t)
    {
        try { return (await node("sendrawtransaction", Convert.ToHexStringLower(t.Sign(_ => PayerSeed)))).GetString()!; }
        catch (RpcException e) when (e.Message.Contains("conflict") || e.Message.Contains("insufficient fee")) { throw new WalletException("The last payment of this validator is still waiting for a block. Try again after the next block."); }
    }

    internal static long Ors(JsonElement e) => (long)Math.Round(e.GetDecimal() * Amount.Coin);
}

/// <summary>What a validator does at this moment.</summary>
public enum ValidatorState
{
    /// <summary>No key on this computer yet.</summary>
    None,
    /// <summary>The key is there, the bond is not.</summary>
    NoBond,
    /// <summary>The bond is sent and waits for a block.</summary>
    Locking,
    /// <summary>The bond is in a block and does not count yet.</summary>
    Waiting,
    Active, Paused,
    /// <summary>The bond is there, but this computer does not mine.</summary>
    NotMining,
    /// <summary>The bond was redeemed and waits its 7 days.</summary>
    Redeeming,
    /// <summary>A restored key: watching whether another computer still signs with it.</summary>
    Watching,
    /// <summary>Another computer signs with this key.</summary>
    Elsewhere,
    /// <summary>Signed two blocks of one checkpoint.</summary>
    Removed,
    /// <summary>The last 7 days of the bond: no more signing.</summary>
    Ending,
    /// <summary>The bond can be taken back.</summary>
    Unlocked,
}

/// <summary>A checkpoint that this validator signed.</summary>
public sealed record SignedBlock(int Height, bool? Final, long Reward);

/// <summary>A validator next to a node: the bond, the name, and the signing of every checkpoint while the app is open.</summary>
/// <param name="wallet">The folder that Bitgem Wallet on this computer has for the network.</param>
public sealed partial class ValidatorService(string folder, string wallet, Network net, NodeCall node, Action<string, bool> log, Func<bool> mines)
{
    /// <summary>A bond is at least this many GEM, and the network counts it in steps.</summary>
    public const int MinGem = 10_000, StepGem = 100;
    public const long FeeMoney = 10 * Amount.Coin;
    /// <summary>The lock times in days, the first is the usual one.</summary>
    public static readonly int[] LockTimes = [30, 180, 365];
    private const int Interval = 12, WatchBlocks = 24;
    private readonly SemaphoreSlim _one = new(1);
    private readonly Dictionary<int, DateTime> _sent = [];
    private readonly CancellationTokenSource _stop = new();
    private string _said = "";
    private DateTime _keyAt;
    private string? _keyProblem;
    private List<SignedBlock> _rows = [];
    private long _lastReward = -1;
    private Task? _loop;

    public string KeyFile { get; } = Path.Combine(folder, "validator.json");
    private string HistoryFile => Path.Combine(folder, "validator-blocks.json");
    public ValidatorKeys? Keys { get; private set; }
    public ValidatorState State { get; private set; }
    /// <summary>The address that the bond and its reward go back to, or null while there is no bond.</summary>
    public string? Owner => Info is { } v && v.TryGetProperty("owner", out var o) ? o.GetString() : State == ValidatorState.Locking ? _far is null ? Keys?.Owner : _farOwner : null;
    /// <summary>The address that gets the reward every day, once the bond is in a block.</summary>
    public string? RewardTo => Info is { } v && v.TryGetProperty("rewardaddress", out var a) ? a.GetString() : null;
    /// <summary>What this validator needs to open a mining pool: its GEM must be locked.</summary>
    public PoolKey? PoolKey => KeyId is { } id && Info is { } v && v.TryGetProperty("end", out _) && RewardTo is { } to && State is not (ValidatorState.None or ValidatorState.NoBond or ValidatorState.Locking or ValidatorState.Redeeming or ValidatorState.Removed or ValidatorState.Unlocked or ValidatorState.Elsewhere) ? new(Keys?.Seed ?? "", id, to) : null;
    /// <summary>The node's answer about this validator, once its bond is in a block.</summary>
    public JsonElement? Info { get; private set; }
    public int Height { get; private set; }
    /// <summary>The node's answer about staking on the whole network.</summary>
    public JsonElement? Stake { get; private set; }
    public Network Net => net;
    /// <summary>What keeps it from working, or null.</summary>
    public string? Problem { get; private set; }
    /// <summary>The GEM of a bond that waits for its block.</summary>
    public long? SentGem { get; private set; }
    /// <summary>Sent to the bond and not in a block yet: how much, and the bond before it.</summary>
    private (int Gem, long Before, DateTime At)? _adding;
    public int Adding => _far is not null ? _farAdding : _adding is { } a && Info is { } v && ValidatorKeys.Ors(v.GetProperty("bond")) == a.Before && DateTime.UtcNow - a.At < TimeSpan.FromHours(20) ? a.Gem : 0;
    public void Added(int gem) { if (_far is { } far) { _farAdding = gem; _ = far.TellAsync("v.added", [gem]); return; } if (Info is { } v) _adding = (gem, ValidatorKeys.Ors(v.GetProperty("bond")), DateTime.UtcNow); }
    /// <summary>The node answered at least once.</summary>
    public bool Known { get; private set; }
    /// <summary>It should keep signing, so the app should stay open.</summary>
    public bool Works => State is ValidatorState.Active or ValidatorState.Waiting or ValidatorState.Locking or ValidatorState.Watching;
    /// <summary>The newest checkpoints it signed, the newest first.</summary>
    public IReadOnlyList<SignedBlock> Rows { get { lock (_sent) return [.. _rows]; } }

    /// <summary>First block that can close the first checkpoint after the waiting day.</summary>
    public int ActiveFrom => Info is { } v ? (v.GetProperty("height").GetInt32() + 288 + Interval - 1) / Interval * Interval : 0;

    private void LoadKeys()
    {
        _keyProblem = null;
        // A file that cannot be read stays as it is, and the page says so.
        try { if (File.Exists(KeyFile)) Keys = ValidatorKeys.Load(KeyFile, net); }
        catch (Exception e) when (e is WalletException or IOException or UnauthorizedAccessException) { Problem = _keyProblem = $"{KeyFile}: {e.Message}"; }
        if (Keys is not null) _keyAt = File.GetLastWriteTimeUtc(KeyFile);
        try { if (File.Exists(HistoryFile)) _rows = JsonSerializer.Deserialize<List<SignedBlock>>(File.ReadAllText(HistoryFile)) ?? []; }
        catch (Exception e) when (e is JsonException or IOException) { }
    }

    public void Begin()
    {
        if (_far is null) LoadKeys();
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                await RoundAsync();
                try { await Task.Delay(_far is not null ? 1000 : net.Practice ? 2000 : Info is null ? 3000 : 15000, _stop.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    public async Task CloseAsync() { _stop.Cancel(); if (_loop is { } l) await l; }

    /// <summary>Takes a key file that was saved in Bitgem Wallet, perhaps on another computer.</summary>
    public async Task OpenKeyAsync(string file)
    {
        if (_far is { } far) { ValidatorKeys.Load(file, net); await far.CallAsync("v.open", File.ReadAllText(file)); return; }
        await _one.WaitAsync();
        try { await PutAsync(file, false); }
        finally { _one.Release(); }
        await RoundAsync();
    }

    /// <summary>For a wallet on a phone: the scripts of the bond that it will sign and send, or what stands in the way.
    /// "have" when this key has its bond already, "next" when it can never have one again.</summary>
    public async Task<JsonObject> BondForPhoneAsync(byte[] sign, byte[] pay, ValidatorRequest r)
    {
        if (_far is { } far) return JsonNode.Parse((await far.CallAsync("v.bond", Convert.ToHexStringLower(sign), Convert.ToHexStringLower(pay), r)).GetRawText())!.AsObject();
        var id = Convert.ToHexStringLower(SHA256.HashData(Mldsa.PublicKey(sign)).Reverse().ToArray());
        // Before any GEM is locked: this computer must be able to take the key afterwards.
        if (Keys is { } old && old.Id != id) await MayReplaceAsync(old);
        var v = await node("getvalidator", id);
        if (v.TryGetProperty("end", out _))
        {
            if (v.TryGetProperty("owner", out var o) && o.GetString() == r.Address) return new() { ["have"] = true };
            throw new WalletException("This validator belongs to another address.");
        }
        if (await WaitsAsync(node, Bech32m.Encode(net.Hrp, SHA256.HashData(Mldsa.PublicKey(pay))))) return new() { ["have"] = true };
        if ((NameProblem(r.Name) ?? GemProblem(r.Gem)) is { } wrong) throw new WalletException(wrong);
        var seed = Convert.ToHexStringLower(sign);
        try
        {
            var made = await node("makebond", (decimal)r.Gem, r.Commission, r.Address, seed, r.Days, 0, r.Renew, r.RewardTo);
            var answer = new JsonObject { ["lock"] = made.GetProperty("lock").GetString(), ["record"] = made.GetProperty("record").GetString() };
            if (r.Name.Length > 0) answer["name"] = (await node("makename", seed, r.Name)).GetProperty("record").GetString();
            return answer;
        }
        catch (RpcException e) when (e.Message.Contains("never have a bond again")) { return new() { ["next"] = true }; }
    }

    /// <summary>The validator's keys from a phone.</summary>
    /// <param name="fresh">The bond was sent just now, so no other computer can have signed with them.</param>
    public async Task TakeSeedsAsync(byte[] sign, byte[] pay, string owner, bool fresh)
    {
        if (_far is { } far) { await far.CallAsync("v.seeds", Convert.ToHexStringLower(sign), Convert.ToHexStringLower(pay), owner, fresh); return; }
        await _one.WaitAsync();
        var file = KeyFile + ".phone";
        try
        {
            Directory.CreateDirectory(folder);
            ValidatorKeys.Give(file, net, Convert.ToHexStringLower(sign), Convert.ToHexStringLower(pay), owner, !fresh);
            await PutAsync(file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new WalletException($"The key could not be saved on the PC: {e.Message}"); }
        finally { File.Delete(file); _one.Release(); }
        _ = Task.Run(RoundAsync);
    }

    /// <summary>A key that never had GEM can go, and one that its wallet can make again; one with a bond never.</summary>
    private async Task MayReplaceAsync(ValidatorKeys old)
    {
        if ((await node("getvalidator", old.Id)).TryGetProperty("end", out _) || old.Owner is null && await old.BalanceAsync(node) > 0) throw new WalletException("This computer already has a validator with GEM. Its key is never replaced.");
    }

    private async Task PutAsync(string file, bool handed)
    {
        var given = ValidatorKeys.Load(file, net);
        if (Keys is { } old)
        {
            // The same key again: what is here knows what it has signed.
            if (old.Id == given.Id) { _keyAt = DateTime.UtcNow; return; }
            await MayReplaceAsync(old);
            File.Move(KeyFile, KeyFile + $".unused-{DateTime.UtcNow:yyyyMMddHHmmss}");
            Keys = null;
        }
        Keys = ValidatorKeys.Restore(file, KeyFile, net, handed && !given.Restored);
        _keyAt = DateTime.UtcNow;
        log(handed ? "Validator key received from Bitgem Wallet" : "Validator key opened", true);
    }

    /// <summary>The key that Bitgem Wallet on this computer left here, if any. It does not stay in the wallet's folder.</summary>
    private async Task ReceiveAsync()
    {
        var file = ValidatorHandover.KeyFile(wallet);
        if (!File.Exists(file)) return;
        try { await PutAsync(file, true); }
        catch (WalletException e) { log($"The key from Bitgem Wallet was not taken: {e.Message}", false); }
        File.Delete(file);
    }

    public async Task PauseAsync(bool on)
    {
        if (_far is { } far) { await far.CallAsync("v.pause", on); return; }
        if (Keys is null) return;
        Keys.Paused = on;
        log(on ? "Signing paused" : "Signing goes on", false);
        await RoundAsync();
    }

    /// <summary>The whole GEM that a person typed, also as 12,000 or 12.000, or null.</summary>
    public static int? ParseGem(string? text) =>
        text?.Trim() is { } t && System.Text.RegularExpressions.Regex.IsMatch(t, @"^(\d{1,8}|\d{1,3}([,. ])\d{3}(\2\d{3})?)$") ? int.Parse(string.Concat(t.Where(char.IsAsciiDigit)), CultureInfo.InvariantCulture) : null;

    /// <summary>What is wrong with an amount to lock, or null.</summary>
    public static string? GemProblem(int? gem) => gem switch
    {
        null => "Type a whole number, such as 12,000.",
        < MinGem => $"At least {Gems(MinGem)}.",
        > 44_000_000 => "There are never more than 44,000,000 GEM.",
        _ => StepProblem(gem.Value),
    };
    /// <summary>What is wrong with an amount to add to a bond, or null.</summary>
    public static string? AddProblem(int? gem) => gem is null or > 44_000_000 ? GemProblem(gem) : gem < StepGem ? $"At least {Gems(StepGem)}." : StepProblem(gem.Value);
    private static string? StepProblem(int gem) => gem % StepGem == 0 ? null : $"In steps of {StepGem} GEM: {Gems(gem / StepGem * StepGem)} or {Gems((gem / StepGem + 1) * StepGem)}.";
    public static string Gems(int gem) => gem.ToString("N0", CultureInfo.InvariantCulture) + " GEM";

    /// <summary>What is wrong with a name, or null.</summary>
    public static string? NameProblem(string name) => name.Length == 0 ? null
        : name.Length > 24 ? "At most 24 letters."
        : !name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-') ? "Only A to Z, numbers, spaces and dashes."
        : !char.IsAsciiLetterOrDigit(name[0]) || !char.IsAsciiLetterOrDigit(name[^1]) ? "Begin and end with a letter or number."
        : Enumerable.Range(1, name.Length - 1).Any(i => !char.IsAsciiLetterOrDigit(name[i]) && !char.IsAsciiLetterOrDigit(name[i - 1])) ? "One space or dash at a time." : null;

    public async Task NameAsync(string name)
    {
        if (_far is { } far) { await far.CallAsync("v.name", name); return; }
        await _one.WaitAsync();
        try
        {
            if (Keys is not { } k || Info is null) throw new WalletException("The name can be saved once the bond is in a block.");
            await k.PayAsync(node, 0, Script(await node("makename", k.Seed, name), "record"));
            log(name.Length > 0 ? $"New validator name sent: {name}" : "Validator name taken away", true);
        }
        finally { _one.Release(); }
    }

    /// <summary>The address that mining should pay now and then, or null while the network has seen it lately.</summary>
    public string? ProofAddress => Keys is { } k && Info is { } v && v.GetProperty("open").GetBoolean() && v.GetProperty("exit").GetInt32() == 0
        && (v.GetProperty("mined").GetInt32() is var m && (m == 0 || Height - m > 288)) ? Owner ?? k.Address : null;

    private static byte[] Script(JsonElement made, string name) => Convert.FromHexString(made.GetProperty(name).GetString()!);

    private void Say(string what, bool good = false) { if (what != _said) log(what, good); _said = what; }

    private async Task RoundAsync()
    {
        await _one.WaitAsync();
        try
        {
            if (_far is not null) return;
            Height = (await node("getblockcount")).GetInt32();
            net.Reached(Height);
            Stake = await node("getstakeinfo");
            await ReceiveAsync();
            if (Keys is not { } k) { (State, Known, Problem) = (ValidatorState.None, true, _keyProblem); return; }
            var v = await node("getvalidator", k.Id);
            Known = true;
            if (!v.TryGetProperty("end", out _))
            {
                // Gone from the chain: the bond was taken back, or a new one still waits for its block.
                if (Info is not null) _keyAt = default;
                Info = null;
                SentGem = DateTime.UtcNow - _keyAt < TimeSpan.FromHours(20) ? await SentAsync(node, k.Address) : null;
                State = SentGem is not null ? ValidatorState.Locking : ValidatorState.NoBond;
                Problem = null;
                return;
            }
            Info = v;
            Track(v);
            Problem = null;
            if (v.TryGetProperty("spendfrom", out var from) && Height >= from.GetInt32()) State = ValidatorState.Unlocked;
            else if (v.GetProperty("exit").GetInt32() > 0) State = ValidatorState.Redeeming;
            else if (v.GetProperty("removed").GetBoolean()) State = ValidatorState.Removed;
            else if (v.TryGetProperty("sealsuntil", out var until) && Height >= until.GetInt32()) State = ValidatorState.Ending;
            else if (k.Restored && !Watched(k, v.GetProperty("signed").GetInt64())) return;
            else if (k.Paused) State = ValidatorState.Paused;
            else if (!mines()) State = ValidatorState.NotMining;
            else { State = v.GetProperty("active").GetBoolean() ? ValidatorState.Active : ValidatorState.Waiting; await SealAsync(k); }
        }
        catch (Exception e) when (e is HttpRequestException or RpcException or WalletException or IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            if (_far is not null) return;
            // The node is starting, or stopped for a moment.
            Problem = e is RpcException { Code: -32601 } ? "The running Bitgem node is an older version. Update Bitgem Wallet too, or close it." : e is IOException or HttpRequestException ? "Waiting for the Bitgem node" : e.Message;
        }
        catch (OperationCanceledException) { }
        finally { _one.Release(); }
    }

    /// <summary>Whether a payment to this address is still waiting for a block. A new bond brings the fee money there.</summary>
    internal static async Task<bool> WaitsAsync(NodeCall node, string address) => await SentAsync(node, address) is not null;

    /// <summary>The GEM in the first output of such a payment, which is the bond, or null when none waits.</summary>
    private static async Task<long?> SentAsync(NodeCall node, string address)
    {
        foreach (var id in (await node("getrawmempool")).EnumerateArray())
        {
            JsonElement t;
            try { t = await node("getrawtransaction", id.GetString(), true); } catch (RpcException) { continue; } // got into a block meanwhile
            if (t.GetProperty("vout").EnumerateArray().Any(o => o.GetProperty("scriptPubKey").TryGetProperty("address", out var a) && a.GetString() == address)) return ValidatorKeys.Ors(t.GetProperty("vout")[0].GetProperty("value"));
        }
        return null;
    }

    /// <summary>A restored key signs only after two checkpoints without a sign of another computer with the same key.</summary>
    private bool Watched(ValidatorKeys k, long signed)
    {
        if (k.WatchFrom is not { } from) { k.WatchFrom = (Height, signed); State = ValidatorState.Watching; return false; }
        if (signed > from.Signed) { State = ValidatorState.Elsewhere; k.WatchFrom = (Height, signed); Say("Another computer signs with this validator key, so this one does not"); return false; }
        if (Height < from.Height + WatchBlocks) { if (State != ValidatorState.Elsewhere) State = ValidatorState.Watching; return false; }
        k.WatchDone();
        return true;
    }

    private async Task SealAsync(ValidatorKeys k)
    {
        var seal = await node("makeseal", k.Seed);
        if (seal.GetProperty("status").GetString() != "sign") return;
        int h = seal.GetProperty("height").GetInt32();
        var hash = seal.GetProperty("hash").GetString()!;
        // Never two blocks of one checkpoint: after a reorganisation the block at h may differ.
        if (k.Signed(h) is { } before && before != hash) { Say($"Block {h:N0} changed after it was signed, so it is not signed again"); return; }
        if (_sent.TryGetValue(h, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(30)) return;
        k.Remember(h, hash);
        try { await k.PayAsync(node, 0, Script(seal, "record")); }
        catch (Exception e) when (e is RpcException or WalletException) { Problem = $"Block {h:N0} could not be signed: {e.Message}"; Say(Problem); return; }
        lock (_sent)
        {
            _sent[h] = DateTime.UtcNow;
            if (_rows.All(r => r.Height != h)) { _rows.Insert(0, new(h, null, 0)); if (_rows.Count > 200) _rows.RemoveAt(200); }
        }
        SaveRows();
        Say($"Signed block {h:N0}", true);
    }

    /// <summary>Follows what became of the signed checkpoints: a checkpoint is decided 12 blocks later.</summary>
    private void Track(JsonElement v)
    {
        long reward = ValidatorKeys.Ors(v.GetProperty("reward")) + ValidatorLook.PaidOf(v);
        int last = v.TryGetProperty("lastfinal", out var f) ? f.GetInt32() : -1;
        bool changed = false;
        lock (_sent)
        {
            for (int i = _rows.Count - 1; i >= 0; i--)
            {
                var r = _rows[i];
                if (r.Final is not null || Height < r.Height + Interval) continue;
                // The reward grew by what this checkpoint paid; after a longer break only the newest one is known.
                bool final = r.Height == last || r.Height < last && _lastReward >= 0 && reward > _lastReward;
                _rows[i] = r with { Final = final, Reward = final && r.Height == last && _lastReward >= 0 ? reward - _lastReward : 0 };
                changed = true;
            }
        }
        _lastReward = reward;
        if (changed) SaveRows();
    }

    private void SaveRows()
    {
        try { lock (_sent) File.WriteAllText(HistoryFile, JsonSerializer.Serialize(_rows)); } catch (IOException) { }
    }

    /// <summary>How the reward of this validator's part is divided, in percent: own bond, commission, ticket owners.</summary>
    public static (double Bond, double Commission, double Owners) Split(long bondWeight, long weight, double commission)
    {
        if (weight <= 0) return (100, 0, 0);
        double own = 100.0 * bondWeight / weight, tickets = 100 - own, fee = tickets * commission / 100;
        return (own, fee, tickets - fee);
    }
}
