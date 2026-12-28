// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>What a contract action does: GEM into the account, GEM out of it, or a call.</summary>
public enum CallKind { MoveIn, MoveOut, Call }

/// <summary>What the node said when it tried a call without sending it.</summary>
public sealed record CallTry(bool Works, string Status, long GasUsed, long Deposit, string? Created, string Output, string? Error);

/// <summary>A contract action that is ready to sign. <paramref name="Fee"/> is the size fee and the gas at most.</summary>
public sealed record CallPlan(CallKind Kind, string To, long GemIn, long Value, byte[] Input, long GasLimit, long SizeFee, IReadOnlyList<TxInput> Inputs, IReadOnlyList<TxOutput> Outputs, CallTry Tried)
{
    public long GasFee => GasLimit * ContractService.GasPrice;
    public long Fee => SizeFee + GasFee;
}

/// <summary>A call of this wallet, kept to show its history.</summary>
public sealed class CallNote
{
    public string TxId { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset Time { get; set; }
}

/// <summary>A token contract that this wallet watches.</summary>
public sealed class GemToken
{
    public string Contract { get; set; } = "";
    public string Name { get; set; } = "";
    public string Symbol { get; set; } = "";
    public int Decimals { get; set; }
    /// <summary>The link of its metadata (contractURI), if it has one.</summary>
    public string? Link { get; set; }
}

/// <summary>What happened to a call, from the node's receipt.</summary>
public sealed record CallState(CallNote Note, bool InBlock, int Height, string Status, long GasUsed, long Deposit, string? Created, IReadOnlyList<(string Contract, string[] Topics, string Data)> Logs);

/// <summary>
/// Smart contracts of a GEM wallet (docs/CONTRACTS.md). The wallet has one contract account: the
/// first 20 bytes of the key hash of its first address. Every action is signed by that key, so the
/// first input is always a coin of that address, and the change goes back there.
/// </summary>
public sealed class ContractService(Node node, Vault vault, Network net)
{
    /// <summary>Ors per gas: the least the network takes, and what the wallet pays.</summary>
    public const long GasPrice = 1;
    public const string Withdraw = "0x0000000000000000000000000000000000000d5b";
    private const long MinWithdrawal = 1000, Margin = 5000, MaxGas = 30_000_000;
    /// <summary>100 bytes at 10,000 ors: what a new account keeps locked.</summary>
    public const long AccountDeposit = 1_000_000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string KeyAddress(OpenWallet w) => w.Addresses[0][0];
    public string Account(OpenWallet w) => AccountOf(Bech32m.Decode(KeyAddress(w), net));
    public static string AccountOf(byte[] keyHash) => "0x" + Convert.ToHexStringLower(keyHash.AsSpan(0, 20));

    public static bool IsAccount(string s) => s.Length == 42 && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && s[2..].All(Uri.IsHexDigit);
    public static string CheckAccount(string s)
    {
        s = s.Trim().ToLowerInvariant();
        return IsAccount(s) ? s : throw new WalletException("A contract address is 0x and 40 letters 0-9 and a-f.");
    }

    // ---------------------------------------------------------------- reading

    public async Task<(long Balance, bool Exists, int CodeSize, bool Closed)> AccountAsync(string account)
    {
        var a = await node.CallAsync("getaccount", account);
        return (Amount.FromGem(a.GetProperty("balance").GetDecimal()), a.GetProperty("exists").GetBoolean(), a.GetProperty("codesize").GetInt32(), a.TryGetProperty("closed", out var c) && c.GetBoolean());
    }

    /// <summary>Run a call on the node without sending it.</summary>
    public async Task<CallTry> TryAsync(string from, string to, byte[] input, long value, long fund, long gas = 10_000_000)
    {
        var r = await node.CallAsync("callcontract", to.Length == 0 ? "-" : to, Convert.ToHexStringLower(input), from, (value / (decimal)Amount.Coin).ToString(Inv), gas, (fund / (decimal)Amount.Coin).ToString(Inv));
        if (!r.GetProperty("valid").GetBoolean()) return new(false, "invalid", 0, 0, null, "", r.TryGetProperty("error", out var e) ? e.GetString() : "The call cannot be made.");
        var status = r.GetProperty("status").GetString()!;
        return new(status == "success", status, r.GetProperty("gasused").GetInt64(), Amount.FromGem(r.GetProperty("deposit").GetDecimal()), r.TryGetProperty("created", out var c) ? c.GetString() : null, r.GetProperty("output").GetString()!, null);
    }

    private async Task<byte[]?> ViewAsync(string from, string contract, byte[] input)
    {
        var t = await TryAsync(from, contract, input, 0, 0, 1_000_000);
        return t.Works ? Convert.FromHexString(t.Output) : null;
    }

    /// <summary>Name, symbol and decimals of an BIT-44 token (the ERC-20 form), or null if the contract is not one.</summary>
    public async Task<GemToken?> TokenAsync(string from, string contract)
    {
        var name = Abi.String(await ViewAsync(from, contract, Abi.Call("name()")));
        var symbol = Abi.String(await ViewAsync(from, contract, Abi.Call("symbol()")));
        var decimals = Abi.Uint(await ViewAsync(from, contract, Abi.Call("decimals()")));
        if (symbol is null || decimals is null || decimals > 36) return null;
        var link = Abi.String(await ViewAsync(from, contract, Abi.Call("contractURI()")));
        return new() { Contract = contract, Name = name ?? symbol, Symbol = symbol, Decimals = (int)decimals, Link = string.IsNullOrWhiteSpace(link) ? null : link.Trim() };
    }

    public async Task<BigInteger?> TokenBalanceAsync(string account, string contract) =>
        Abi.Uint(await ViewAsync(account, contract, Abi.Call("balanceOf(address)", Abi.Address(account))));

    /// <summary>The receipt of a call, or a call that waits for a block.</summary>
    public async Task<CallState> StateAsync(CallNote n)
    {
        try
        {
            var r = await node.CallAsync("getcallreceipt", n.TxId);
            var logs = r.GetProperty("logs").EnumerateArray().Select(l => (l.GetProperty("address").GetString()!, l.GetProperty("topics").EnumerateArray().Select(t => t.GetString()!).ToArray(), l.GetProperty("data").GetString()!)).ToList();
            return new(n, true, r.GetProperty("height").GetInt32(), r.GetProperty("status").GetString()!, r.GetProperty("gasused").GetInt64(), Amount.FromGem(r.GetProperty("deposit").GetDecimal()), r.TryGetProperty("created", out var c) ? c.GetString() : null, logs);
        }
        catch (RpcException)
        {
            bool waiting;
            try { await node.CallAsync("getmempoolentry", n.TxId); waiting = true; } catch (RpcException) { waiting = false; }
            return new(n, false, 0, waiting ? "waiting" : "gone", 0, 0, null, []);
        }
    }

    // ---------------------------------------------------------------- sending

    /// <summary>
    /// Plan an action. <paramref name="to"/> is the contract, empty to make one; for Move in and Move out
    /// it is set here. The node tries the call first, and the gas limit comes from that trial.
    /// </summary>
    public async Task<CallPlan> PlanAsync(OpenWallet w, CallKind kind, string to, byte[] input, long value, double rate)
    {
        if (!w.Ready) throw new WalletException("The wallet is still loading. Try again in a moment.");
        var keyAddress = KeyAddress(w);
        var keyHash = Bech32m.Decode(keyAddress, net);
        var account = AccountOf(keyHash);
        long gemIn;
        switch (kind)
        {
            case CallKind.MoveIn:
                if (value < MinWithdrawal) throw new WalletException($"Move at least {Amount.Format(MinWithdrawal)} GEM.");
                (to, input, gemIn, value) = (account, [], value, 0);
                break;
            case CallKind.MoveOut:
                if (value < MinWithdrawal) throw new WalletException($"Move at least {Amount.Format(MinWithdrawal)} GEM.");
                (to, input, gemIn) = (Withdraw, [2, .. keyHash], 0);
                break;
            default:
                if (to.Length > 0) to = CheckAccount(to);
                gemIn = 0;
                break;
        }

        var coins = (await node.CallAsync("listunspent", w.Info.Id, default, 1)).EnumerateArray()
            .Where(c => c.GetProperty("safe").GetBoolean() && c.GetProperty("address").GetString()! is var at && w.Own.ContainsKey(at) && !w.IsVault(at))
            .Select(c => (Address: c.GetProperty("address").GetString()!, Input: new TxInput(c.GetProperty("txid").GetString()!, c.GetProperty("vout").GetUInt32(), Amount.FromGem(c.GetProperty("amount").GetDecimal()), Bech32m.Decode(c.GetProperty("address").GetString()!, net))))
            .OrderByDescending(c => c.Input.Value).ToList();
        var first = coins.FirstOrDefault(c => c.Address == keyAddress);
        if (first.Input is null) throw new NeedsKeyCoinException(keyAddress);

        // GEM that a call sends, and the gas, are paid from the account; Move in brings them along.
        var tried = await TryAsync(account, to, input, value, gemIn);
        if (!tried.Works) throw new WalletException(TryProblem(tried));
        var gas = Math.Min(MaxGas, tried.GasUsed + tried.GasUsed / 5 + Margin);
        var (balance, exists, _, _) = await AccountAsync(account);
        // The trial gives a new account its own deposit for free; the real call pays it.
        if (!exists) tried = tried with { Deposit = tried.Deposit + AccountDeposit };
        var need = value + Math.Max(0, tried.Deposit) - gemIn;
        if (kind != CallKind.MoveIn && balance < need) throw new WalletException($"The contract account has {Amount.Format(balance)} GEM; this needs {Amount.Format(need)} GEM. Move GEM in first.");

        var item = Transaction.CallItem(gas, GasPrice, value, input);
        var rateK = (long)Math.Ceiling(rate * 1000);
        long SizeFee(int inputs, int outputs) => (Transaction.VirtualSize(inputs, outputs, item.Length) * rateK + 999) / 1000;
        var callOut = new TxOutput(gemIn, [], to.Length == 0 ? new byte[20] : Convert.FromHexString(to[2..]));
        List<TxInput> inputs = [first.Input];
        var rest = coins.Where(c => c.Input != first.Input).Select(c => c.Input).ToList();
        while (true)
        {
            var sum = inputs.Sum(i => i.Value);
            var fee = SizeFee(inputs.Count, 2) + gas * GasPrice;
            var change = sum - gemIn - fee;
            if (change >= MinWithdrawal)
                return new(kind, to, gemIn, value, input, gas, SizeFee(inputs.Count, 2), inputs, [callOut, new(change, keyHash)], tried);
            if (rest.Count == 0 || inputs.Count >= 90) throw new WalletException($"Not enough GEM. With the network fee this needs {Amount.Format(gemIn + fee + MinWithdrawal)} GEM.");
            inputs.Add(rest[0]);
            rest.RemoveAt(0);
        }
    }

    private static string TryProblem(CallTry t) => t.Error ?? t.Status switch
    {
        "revert" => "The contract refused this call (revert). Nothing was sent.",
        "out of gas" => "The call needs more gas than one call may use. Nothing was sent.",
        "no deposit" => "The contract account cannot pay the storage deposit. Move GEM in first.",
        _ => $"The call would fail ({t.Status}). Nothing was sent.",
    };

    /// <summary>Sign and send. Returns the transaction id.</summary>
    public async Task<string> SendAsync(OpenWallet w, CallPlan p, string text)
    {
        byte[] raw;
        using (var keys = vault.Keys(w.Info))
        {
            raw = new Transaction(p.Inputs, p.Outputs, Transaction.CallItem(p.GasLimit, GasPrice, p.Value, p.Input)).Sign(i =>
            {
                var own = w.Own[Bech32m.Encode(net.Hrp, i.KeyHash)];
                return keys.Seed(own.Chain, own.Index);
            });
        }
        string id;
        try { id = (await node.CallAsync("sendrawtransaction", Convert.ToHexStringLower(raw), 0)).GetString()!; }
        catch (RpcException e) { throw new WalletException($"The network did not accept the call, and nothing was sent. ({e.Message})"); }
        w.Info.Calls.Insert(0, new() { TxId = id, Text = text, Time = DateTimeOffset.UtcNow });
        if (w.Info.Calls.Count > 200) w.Info.Calls.RemoveRange(200, w.Info.Calls.Count - 200);
        try { vault.Save(); } catch (IOException) { }
        return id;
    }

    /// <summary>The token contracts that the calls of this wallet touched (their Transfer events).</summary>
    public static IEnumerable<string> TokensIn(CallState s) =>
        s.Logs.Where(l => l.Topics.Length == 3 && l.Topics[0] == Abi.TransferTopic).Select(l => l.Contract);
}

/// <summary>The first input of a call must be a coin of the wallet's first address.</summary>
public sealed class NeedsKeyCoinException(string address) : WalletException("The contract account signs with the key of the first address of this wallet, and that address has no coin yet. Send some GEM to it first.")
{
    public string Address => address;
}

/// <summary>The few pieces of the contract ABI the wallet needs.</summary>
public static class Abi
{
    /// <summary>keccak256("Transfer(address,address,uint256)"), the event of BIT-44 token (the ERC-20 form)s.</summary>
    /// <summary>keccak256("Transfer(address,address,uint256)"), written out so that reading logs needs no native library.</summary>
    public const string TransferTopic = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";

    public static byte[] Selector(string signature) => Secp256k1.Keccak(Encoding.ASCII.GetBytes(signature))[..4];
    public static byte[] Call(string signature, params byte[][] args) => [.. Selector(signature), .. args.SelectMany(a => a)];
    public static byte[] Address(string account) { var w = new byte[32]; Convert.FromHexString(account[2..]).CopyTo(w, 12); return w; }
    public static byte[] Uint(BigInteger v)
    {
        var b = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (b.Length > 32) throw new WalletException("The number is too large.");
        var w = new byte[32];
        b.CopyTo(w, 32 - b.Length);
        return w;
    }

    public static BigInteger? Uint(byte[]? r) => r is { Length: >= 32 } ? new BigInteger(r.AsSpan(0, 32), isUnsigned: true, isBigEndian: true) : null;

    public static string? String(byte[]? r)
    {
        if (r is null || r.Length < 64) return null;
        var off = Uint(r[..32]);
        if (off is null || off > r.Length - 32) return null;
        var len = Uint(r[(int)off.Value..((int)off.Value + 32)]);
        if (len is null || off + 32 + len > r.Length || len > 1000) return null;
        var s = Encoding.UTF8.GetString(r, (int)off.Value + 32, (int)len.Value);
        return new string(s.Where(c => !char.IsControl(c)).ToArray());
    }

    /// <summary>A token amount from text with up to <paramref name="decimals"/> places.</summary>
    public static BigInteger Parse(string text, int decimals)
    {
        var t = text.Trim().Replace("_", "");
        if (t.Contains(',')) throw new WalletException("Use a point for decimals and no commas, for example 1250.5");
        var parts = t.Split('.');
        if (parts.Length > 2 || parts[0].Length == 0 && (parts.Length == 1 || parts[1].Length == 0) || !parts.All(p => p.All(char.IsAsciiDigit))) throw new WalletException("Enter an amount, for example 1250.5");
        var frac = parts.Length == 2 ? parts[1] : "";
        if (frac.Length > decimals) throw new WalletException($"This token has {decimals} decimal places.");
        return BigInteger.Parse((parts[0].Length == 0 ? "0" : parts[0]) + frac.PadRight(decimals, '0'), CultureInfo.InvariantCulture);
    }

    public static string Format(BigInteger v, int decimals)
    {
        var s = v.ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        var whole = BigInteger.Parse(s[..(s.Length - decimals)], CultureInfo.InvariantCulture).ToString("#,##0", CultureInfo.InvariantCulture);
        var frac = decimals == 0 ? "" : s[^decimals..].TrimEnd('0');
        return frac.Length == 0 ? whole : $"{whole}.{frac}";
    }
}
