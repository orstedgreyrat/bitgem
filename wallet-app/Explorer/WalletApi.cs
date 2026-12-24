// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Text.Json;
using Bitgem.Wallet;

namespace Bitgem.Explorer;

/// <summary>
/// For Bitgem Wallet on phones, which run no node (DESIGN.md, "Phones"): with --wallet-api the explorer tells a phone the
/// coins and payments of its addresses and passes its signed payments to the node. The phone keeps its keys and checks
/// what it signs itself; this server sees the addresses it asks about. On the test network for now; at the launch phones
/// read compact block filters (BIP 157/158) from any node instead.
/// </summary>
public static class WalletApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    /// <summary>A wallet looks 100 addresses ahead on two chains, as on the PC.</summary>
    public const int MaxAddresses = 1000;

    public sealed record Ask(List<string>? Addresses);
    public sealed record Send(string? Hex);

    public static void Map(WebApplication app, Explorer x)
    {
        app.MapPost("/api/wallet", (Ask ask) =>
        {
            var list = (ask.Addresses ?? []).Select(a => a.Trim().ToLowerInvariant()).Distinct().ToList();
            if (list.Count == 0 || list.Count > MaxAddresses) return Results.BadRequest(new { error = $"Ask for 1 to {MaxAddresses} addresses" });
            foreach (var a in list) { try { Bech32m.Decode(a, x.Net); } catch (WalletException e) { return Results.BadRequest(new { error = $"{a}: {e.Message}" }); } }
            var own = list.ToHashSet();
            var (coins, txs, used) = x.Index.Wallet(list);
            var waiting = x.WaitingTxs;
            // Waiting payments spend coins of the chain, and may pay these addresses.
            var spentByWaiting = waiting.SelectMany(t => t.Ins).Where(i => i.PrevTx is not null).Select(i => (i.PrevTx!, i.PrevN)).ToHashSet();
            var mine = waiting.Where(t => t.Outs.Any(o => o.Address is { } a && own.Contains(a)) || t.Ins.Any(i => i.Address is { } a && own.Contains(a))).ToList();
            int height = x.Index.Height;
            var tip = x.Index.Block(height);
            var fees = x.Fees();
            var result = new
            {
                height,
                // The new coins of the newest block, without its fees: see Finality in the wallet.
                reward = tip is null ? 0 : tip.Reward - tip.Fees,
                // ors per virtual byte for each speed
                fees = new { slow = fees.Low, normal = fees.Medium, fast = fees.High, least = fees.None },
                used = used.Concat(mine.SelectMany(t => t.Outs.Select(o => o.Address).Where(a => a is not null && own.Contains(a)))).Distinct(),
                coins = coins.Where(c => !spentByWaiting.Contains((c.Tx.Id, c.N)))
                    .Select(c => Coin(c.Tx, c.N, height, x.Net.Maturity))
                    .Concat(mine.SelectMany(t => t.Outs.Select((o, n) => (o, n)).Where(p => p.o.Address is { } a && own.Contains(a) && !spentByWaiting.Contains((t.Id, p.n))).Select(p => Coin(t, p.n, height, x.Net.Maturity)))),
                txs = mine.OrderByDescending(t => t.Time).Concat(txs).Take(100).Select(t => new
                {
                    id = t.Id,
                    height = t.Height,
                    confirmations = t.Height < 0 ? 0 : height - t.Height + 1,
                    time = t.Time,
                    fee = t.Fee,
                    coinbase = t.Coinbase,
                    ins = t.Ins.Select(i => new { address = i.Address, value = i.Value }),
                    outs = t.Outs.Select(o => new { address = o.Address, value = o.Value }),
                }),
            };
            return Results.Json(result, Json);
        });
        app.MapPost("/api/send", async (Send s) =>
        {
            var hex = (s.Hex ?? "").Trim().ToLowerInvariant();
            if (hex.Length == 0 || hex.Length > 400_000 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit)) return Results.BadRequest(new { error = "Send a signed transaction as hexadecimal" });
            try { return Results.Json(new { id = (await x.Node.CallAsync("sendrawtransaction", hex)).GetString() }, Json); }
            catch (RpcException e) { return Results.BadRequest(new { error = e.Message }); }
        });
    }

    private static object Coin(TxInfo t, int n, int height, int maturity) => new
    {
        tx = t.Id,
        n,
        address = t.Outs[n].Address,
        value = t.Outs[n].Value,
        height = t.Height,
        coinbase = t.Coinbase,
        // A mining reward can be spent after 100 blocks, on the test network after 10.
        maturing = t.Coinbase && (t.Height < 0 || height - t.Height + 1 < maturity),
    };
}
