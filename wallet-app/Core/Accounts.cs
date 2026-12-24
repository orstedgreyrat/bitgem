// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>A payment that is ready to sign, on a network where a wallet has one address with a balance.</summary>
/// <param name="MaxFee">In the coin of the network. The real fee can be lower.</param>
/// <param name="Extra">What a person should know about the fee, or empty.</param>
public abstract record CoinPayment(Asset Asset, string To, BigInteger Value, BigInteger MaxFee, string Extra);

/// <summary>Balances and payments on such networks, through a public server for each. The server sees the address, never a key.
/// Everything runs on the thread that calls, which must have a queue of its own like the thread of a window.</summary>
public interface IAccountService
{
    IReadOnlyList<CoinNetwork> Networks { get; }
    /// <summary>The server that is asked when the person has not chosen one.</summary>
    string Standard(CoinNetwork net);
    /// <summary>Makes sure that an address is a server of this network. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    Task CheckServerAsync(CoinNetwork net, string url);
    Task RefreshAsync(OpenWallet w, CancellationToken stop);
    /// <summary>Check the payment and find its fee. A null value sends everything.</summary>
    Task<CoinPayment> PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value);
    /// <summary>Sign and send. Returns the transaction id.</summary>
    Task<string> SendAsync(OpenWallet w, CoinPayment p, string note);
    /// <summary>Ask the network about a token.</summary>
    Task<TokenInfo> FindTokenAsync(CoinNetwork net, string contract);
}

/// <summary>What happened to a payment that waited.</summary>
internal sealed record Receipt(EvmEntry Entry, bool Ok, BigInteger Fee);

/// <summary>The server of one network: the one that the person chose, or else the first of the standard ones that works.</summary>
/// <param name="check">Makes sure that an address is a server of the network.</param>
internal sealed class ServerLine(Func<string?> own, string[] standard, Func<string, CancellationToken, Task> check)
{
    private int _which;
    private string _checked = "";
    public string Standard => standard[_which];

    /// <summary>Ask a question. When a standard server does not answer, the next one is asked. A server that the person chose is never replaced.</summary>
    /// <param name="once">For sending. Another server would only say that it is too late when the first one took the payment before the connection broke.</param>
    public async Task<T> AskAsync<T>(Func<string, Task<T>> ask, CancellationToken stop, bool once = false)
    {
        for (int n = 1; ; n++)
        {
            var url = (own() ?? Standard).TrimEnd('/');
            try
            {
                if (_checked != url) { await check(url, stop); _checked = url; }
                return await ask(url);
            }
            catch (HttpRequestException) when (own() is null)
            {
                if (Standard.TrimEnd('/') == url) _which = (_which + 1) % standard.Length; // several questions can fail together
                if (once || n >= standard.Length) throw;
            }
        }
    }

    /// <summary>Look for something in every standard server, because some forget what is old. Not sure means that one did not answer.</summary>
    public async Task<(JsonElement? Found, bool Sure)> SearchAsync(Func<string, Task<JsonElement>> ask, Func<JsonElement, bool> found, CancellationToken stop)
    {
        var sure = true;
        foreach (var url in own() is { } o ? [o.TrimEnd('/')] : standard)
        {
            try
            {
                await check(url, stop);
                if (await ask(url) is var r && found(r)) return (r, true);
            }
            catch (Exception e) when (e is HttpRequestException or RpcException or WalletException) { sure = false; }
        }
        return (null, sure);
    }
}

/// <summary>What the services of these networks have in common.</summary>
internal static class Accounts
{
    public const string Nonsense = "The server gave an answer that makes no sense.", Silent = "The server does not answer.";

    /// <summary>One JSON-RPC question.</summary>
    public static async Task<JsonElement> AskAsync(HttpClient http, string url, string method, CancellationToken stop, params object[] args)
    {
        var root = await PostAsync(http, url, new { jsonrpc = "2.0", id = 1, method, @params = args }, stop);
        try
        {
            if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object) throw new RpcException(e.GetProperty("code").GetInt32(), EvmService.Clean((e.GetProperty("message").GetString() ?? "") + Reason(e), 200));
            if (root.TryGetProperty("result", out var r)) return r;
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException) { }
        throw new HttpRequestException(Nonsense);
    }

    /// <summary>Some servers of Solana say only here why they refuse a payment.</summary>
    private static string Reason(JsonElement e) => e.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("err", out var why) && why.ValueKind != JsonValueKind.Null ? $" [{why.GetRawText().Trim('"')}]" : "";

    /// <summary>Send a question and get the JSON object that comes back.</summary>
    public static async Task<JsonElement> PostAsync(HttpClient http, string url, object body, CancellationToken stop)
    {
        try
        {
            using var res = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), stop);
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden) throw new HttpRequestException("The server has too much to do. The app tries again later.");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(stop));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : throw new HttpRequestException(Nonsense);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new HttpRequestException(Nonsense); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new HttpRequestException(Silent); }
    }

    /// <summary>Compare new balances with the old ones and the payments that are done now. What they do not explain becomes a line of activity.</summary>
    public static bool Book(OpenWallet w, CoinNetwork net, IReadOnlyList<Asset> assets, IReadOnlyList<BigInteger> now, IReadOnlyList<Receipt> receipts)
    {
        var changed = receipts.Count > 0;
        var expected = assets.ToDictionary(a => a.Id, a => w.Info.Seen.TryGetValue(a.Id, out var v) ? v : (BigInteger?)null);
        foreach (var r in receipts)
        {
            var e = r.Entry;
            (e.State, e.Fee, e.Raw) = (r.Ok ? EvmState.Done : EvmState.Failed, r.Fee, "");
            expected[net.Id] -= r.Fee;
            if (r.Ok && expected.ContainsKey(e.Coin)) expected[e.Coin] -= e.Value;
        }
        for (int i = 0; i < assets.Count; i++)
        {
            var (id, was) = (assets[i].Id, expected[assets[i].Id]);
            w.Coins[id] = now[i];
            if (was is null && now[i].Sign > 0 || was is not null && was != now[i])
            {
                var kind = was is null ? EvmKind.Found : now[i] > was ? EvmKind.Received : EvmKind.Outside;
                w.Info.Evm.Add(new() { Coin = id, Net = net.Id, Kind = kind, Value = BigInteger.Abs(now[i] - (was ?? 0)), Time = DateTimeOffset.UtcNow });
                changed = true;
            }
            if (!w.Info.Seen.TryGetValue(id, out var old) || old != now[i]) { w.Info.Seen[id] = now[i]; changed = true; }
        }
        return changed;
    }

    public static List<EvmEntry> Waiting(OpenWallet w, CoinNetwork net) => [.. w.Info.Evm.Where(e => e.Net == net.Id && e.State == EvmState.Waiting)];

    /// <summary>What a wallet can send now: its balance without what is on its way out.</summary>
    public static BigInteger Left(OpenWallet w, Asset a, BigInteger balance)
    {
        foreach (var e in Waiting(w, a.Net!))
        {
            if (e.Coin == a.Id) balance -= e.Value;
            if (!a.IsToken) balance -= e.Fee;
        }
        return BigInteger.Max(balance, 0);
    }

    /// <summary>The checks that are the same everywhere.</summary>
    public static void CheckAmount(Asset asset, BigInteger coin, BigInteger have, BigInteger? value)
    {
        var net = asset.Net!;
        if (have.IsZero) throw new WalletException($"There is no {asset.Symbol} on {net.Name} in this wallet yet.");
        if (value > have) throw new WalletException($"Not enough {asset.Symbol}. You have {Units.Format(have, asset.Decimals)}.");
        if (coin.IsZero) throw NoCoinForFee(net);
    }

    public static WalletException NoCoinForFee(CoinNetwork net) => new($"The fee is paid in {net.Symbol}, and this wallet has no {net.Symbol} on {net.Name}.");

    /// <summary>The amount, or everything that the fee leaves. For a token the fee is paid from another balance.</summary>
    public static BigInteger Fit(Asset asset, BigInteger coin, BigInteger have, BigInteger? value, BigInteger fee)
    {
        var net = asset.Net!;
        if (asset.IsToken) return fee > coin ? throw new WalletException($"Not enough {net.Symbol} for the network fee. You have {Units.Short(coin, net.Decimals)} {net.Symbol} on {net.Name}, and it can take up to {Units.Format(fee, net.Decimals)}.") : value ?? have;
        if (value is null && fee >= coin) throw new WalletException("The balance is smaller than the network fee.");
        var v = value ?? coin - fee;
        return v + fee > coin ? throw new WalletException($"Not enough {asset.Symbol}. With the network fee this needs up to {Units.Format(v + fee, net.Decimals)} {asset.Symbol}.") : v;
    }

    /// <summary>Write a signed payment down, then offer it. The order matters: if the connection breaks, nobody knows whether it arrived, and it must not be paid twice.</summary>
    /// <param name="offer">Returns why the network refused, or null.</param>
    public static async Task<string> SendAsync(Vault vault, OpenWallet w, EvmEntry entry, string note, Func<Task<string?>> offer)
    {
        if (w.Info.Evm.Any(e => e.Hash == entry.Hash)) throw new WalletException("You sent exactly this a moment ago. Wait a few seconds, then send it again.");
        w.Info.Evm.Add(entry);
        if (note.Trim().Length > 0) w.Info.Notes[entry.Hash] = note.Trim();
        try { vault.Save(); }
        catch { Forget(); throw; }
        entry.Offered = DateTime.UtcNow;
        string? refused = null;
        try { refused = await offer(); } catch (HttpRequestException) { } // it is offered again until the network has it
        if (refused is null) return entry.Hash;
        Forget();
        vault.Save();
        throw new WalletException($"The network did not accept the payment, and nothing was sent. ({refused})");

        void Forget() { w.Info.Evm.Remove(entry); w.Info.Notes.Remove(entry.Hash); }
    }
}
