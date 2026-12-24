// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>
/// What the known coins cost in dollars. The server is asked for all of them at once, so it learns nothing about the wallet.
/// Binance first; CoinGecko when Binance cannot be reached (some internet providers block exchanges).
/// </summary>
public sealed class Prices(HttpClient http, string server = Prices.Server, string backup = Prices.Backup)
{
    public const string Server = "https://data-api.binance.vision", Backup = "https://api.coingecko.com";
    private static readonly string[] Coins = ["BTC", "ETH", "BNB", "POL", "SOL", "TRX", "USDC"];
    private static readonly Dictionary<string, string> GeckoIds = new()
    {
        ["bitcoin"] = "BTC", ["ethereum"] = "ETH", ["binancecoin"] = "BNB", ["polygon-ecosystem-token"] = "POL", ["solana"] = "SOL", ["tron"] = "TRX", ["usd-coin"] = "USDC",
    };
    private Dictionary<string, decimal> _dollars = [];
    private DateTime _asked, _known;

    /// <summary>Returns whether there are new prices.</summary>
    public async Task<bool> RefreshAsync(CancellationToken stop)
    {
        if (DateTime.UtcNow - _asked < TimeSpan.FromMinutes(1)) return false;
        _asked = DateTime.UtcNow;
        var got = await TryAsync(FromBinanceAsync, stop) ?? await TryAsync(FromGeckoAsync, stop);
        if (got is null) return false;
        got["USDT"] = 1;
        (_dollars, _known) = (got, DateTime.UtcNow);
        return true;
    }

    private static async Task<Dictionary<string, decimal>?> TryAsync(Func<CancellationToken, Task<Dictionary<string, decimal>>> ask, CancellationToken stop)
    {
        try
        {
            var got = await ask(stop);
            return Coins.All(c => got.TryGetValue(c, out var v) && v > 0) ? got : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException || e is OperationCanceledException && !stop.IsCancellationRequested) { return null; }
    }

    private async Task<Dictionary<string, decimal>> FromBinanceAsync(CancellationToken stop)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{server}/api/v3/ticker/price?symbols=[{string.Join(",", Coins.Select(c => $"%22{c}USDT%22"))}]", stop));
        // The prices are in USDT, which stands for a dollar.
        return doc.RootElement.EnumerateArray().ToDictionary(p => p.GetProperty("symbol").GetString()![..^4], p => decimal.Parse(p.GetProperty("price").GetString()!, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
    }

    private async Task<Dictionary<string, decimal>> FromGeckoAsync(CancellationToken stop)
    {
        // CoinGecko refuses questions without a program name.
        using var ask = new HttpRequestMessage(HttpMethod.Get, $"{backup}/api/v3/simple/price?ids={string.Join(",", GeckoIds.Keys)}&vs_currencies=usd");
        ask.Headers.UserAgent.ParseAdd("BitgemWallet/1.0");
        ask.Headers.Accept.ParseAdd("application/json");
        using var r = await http.SendAsync(ask, stop);
        r.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(stop));
        return GeckoIds.Where(p => doc.RootElement.TryGetProperty(p.Key, out _)).ToDictionary(p => p.Value, p => doc.RootElement.GetProperty(p.Key).GetProperty("usd").GetDecimal());
    }

    /// <summary>For example "$12.50", or empty when nobody knows it. An old price is worse than none. A token that the person added has none, whatever it calls itself.</summary>
    public string Text(Asset a, BigInteger value)
    {
        if (a.IsGem || a.Custom || a.TestName.Length > 0 || !_dollars.TryGetValue(a.Symbol, out var price) || DateTime.UtcNow - _known > TimeSpan.FromMinutes(15)) return "";
        var dollars = (double)value / Math.Pow(10, a.Decimals) * (double)price;
        return dollars is > 0 and < 0.01 ? "< $0.01" : "$" + dollars.ToString("N2", CultureInfo.InvariantCulture);
    }
}
