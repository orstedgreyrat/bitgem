// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>A payment on Solana that is ready to sign.</summary>
/// <param name="Opens">The receiver has no account for this token yet, and the payment opens one.</param>
/// <param name="Price">What it pays to get its turn, see <see cref="SolInstruction.WorkPrice"/>.</param>
public sealed record SolPayment(Asset Asset, string To, BigInteger Value, BigInteger MaxFee, bool Opens, ulong Price, string Extra) : CoinPayment(Asset, To, Value, MaxFee, Extra);

/// <summary>Balances and payments on Solana, through a server with the interface of its nodes.</summary>
public sealed class SolanaService(Vault vault, Func<string?> server, HttpClient http, params string[] standard) : IAccountService
{
    private const long MaxFee = 10_000_000, MaxRent = 100_000_000;
    /// <summary>Usually far below 0.0001 SOL, and never above 0.0004.</summary>
    private const ulong MinPrice = 200_000, MaxPrice = 5_000_000;
    public static readonly SolNetwork Net = SolNetwork.Current;
    private static readonly object Confirmed = new { commitment = "confirmed" };
    private readonly SemaphoreSlim _sending = new(1);
    private ServerLine Line => field ??= new(server, standard.Length > 0 ? standard : Net.Standard, CheckServerAsync);
    private (DateTime Time, long Account, long Token) _rent;

    public IReadOnlyList<CoinNetwork> Networks => [Net];
    string IAccountService.Standard(CoinNetwork net) => Line.Standard;
    Task IAccountService.CheckServerAsync(CoinNetwork net, string url) => CheckServerAsync(url);
    async Task<CoinPayment> IAccountService.PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value) => await PlanAsync(w, asset, address, value);
    Task<string> IAccountService.SendAsync(OpenWallet w, CoinPayment p, string note) => SendAsync(w, (SolPayment)p, note);
    Task<TokenInfo> IAccountService.FindTokenAsync(CoinNetwork net, string contract) => throw new WalletException("Other tokens on Solana cannot be added yet.");

    // ---------------------------------------------------------------- the server

    private Task<JsonElement> CallAsync(string method, CancellationToken stop, params object[] args) => Line.AskAsync(url => Accounts.AskAsync(http, url, method, stop, args), stop, method == "sendTransaction");

    /// <summary>Makes sure that an address is a server of this network. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public async Task CheckServerAsync(string url, CancellationToken stop = default)
    {
        EvmService.CheckUrl(url);
        var first = await Accounts.AskAsync(http, url, "getGenesisHash", stop);
        if (first.ValueKind != JsonValueKind.String) throw new HttpRequestException(Accounts.Nonsense);
        if (first.GetString() != Net.Genesis) throw new WalletException($"This server belongs to another network. The wallet needs one of Solana{(Net.TestName.Length > 0 ? " " + Net.TestName : "")}.");
    }

    /// <summary>Read an answer. Anything unexpected in it is the fault of the server.</summary>
    private static T Read<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException or ArgumentException or OverflowException) { throw new HttpRequestException(Accounts.Nonsense); }
    }

    private sealed record Account(long Coins, string Owner, bool Executable, byte[] Data);

    /// <summary>Several accounts, all of the same moment.</summary>
    private async Task<(long Slot, Account?[] List)> AccountsAsync(CancellationToken stop, byte[][] addresses)
    {
        var r = await CallAsync("getMultipleAccounts", stop, addresses.Select(Base58.Encode).ToArray(), new { encoding = "base64", commitment = "confirmed" });
        return Read(() =>
        {
            var list = r.GetProperty("value").EnumerateArray().Select(a => a.ValueKind == JsonValueKind.Null ? null
                : new Account(a.GetProperty("lamports").GetInt64(), a.GetProperty("owner").GetString()!, a.GetProperty("executable").GetBoolean(), Convert.FromBase64String(a.GetProperty("data")[0].GetString()!))).ToArray();
            return list.Length == addresses.Length && list.All(a => a is null || a.Coins >= 0) ? (r.GetProperty("context").GetProperty("slot").GetInt64(), list) : throw new FormatException();
        });
    }

    /// <summary>The balance in the account of a token. It must be of the right owner and the right token.</summary>
    private static BigInteger Tokens(Account? a, byte[] owner, byte[] mint) => a is null || a.Owner != Base58.Encode(SolAddress.TokenProgram) ? 0
        : a.Data.Length >= 165 && a.Data.AsSpan(0, 32).SequenceEqual(mint) && a.Data.AsSpan(32, 32).SequenceEqual(owner) ? BinaryPrimitives.ReadUInt64LittleEndian(a.Data.AsSpan(64)) : throw new HttpRequestException(Accounts.Nonsense);

    // ---------------------------------------------------------------- balances and activity

    public async Task RefreshAsync(OpenWallet w, CancellationToken stop)
    {
        if (!w.Info.Has(Net)) return;
        try { await ReadAsync(w, stop); w.NetProblems.Remove(Net.Id); w.Online.Add(Net.Id); }
        catch (Exception e) when (e is HttpRequestException or RpcException or WalletException) { w.NetProblems[Net.Id] = e.Message; w.Online.Remove(Net.Id); }
    }

    private async Task ReadAsync(OpenWallet w, CancellationToken stop)
    {
        var assets = EvmService.AssetsOf(w.Info).Where(a => a.Net == Net).ToList();
        var me = SolAddress.Bytes(w.SolAddress);
        var (slot, accounts) = await AccountsAsync(stop, [.. assets.Select(a => a.IsToken ? SolAddress.TokenAccount(me, SolAddress.Bytes(a.Contract)) : me)]);
        if (slot < w.Info.SeenBlock.GetValueOrDefault(Net.Id)) return; // a computer of the server that is behind
        BigInteger[] now = [.. assets.Select((a, i) => a.IsToken ? Tokens(accounts[i], me, SolAddress.Bytes(a.Contract)) : accounts[i]?.Coins ?? 0)];
        // Asked after the balances, so what they already contain is known here.
        var waiting = Accounts.Waiting(w, Net);
        var (receipts, sure) = waiting.Count > 0 ? await ResultsAsync(waiting, slot, stop) : ([], true);
        stop.ThrowIfCancellationRequested();

        // Everything is read. From here to the end nothing waits, so nothing can come in between.
        if (!sure || Accounts.Waiting(w, Net).Except(waiting).Any())
        {
            for (int i = 0; i < assets.Count; i++) w.Coins[assets[i].Id] = now[i];
            return;
        }
        w.Info.SeenBlock[Net.Id] = slot;
        if (Accounts.Book(w, Net, assets, now, receipts)) vault.Save();
    }

    /// <summary>What happened to payments up to a moment. Not sure means that one of them could be part of it without the server saying so.</summary>
    private async Task<(List<Receipt> Receipts, bool Sure)> ResultsAsync(List<EvmEntry> waiting, long slot, CancellationToken stop)
    {
        var receipts = new List<Receipt>();
        var (sure, height) = (true, -1L);
        foreach (var part in waiting.Chunk(200))
        {
            var r = await CallAsync("getSignatureStatuses", stop, part.Select(e => e.Hash).ToArray(), new { searchTransactionHistory = true });
            var states = Read(() => r.GetProperty("value").EnumerateArray().Select(s => s.ValueKind == JsonValueKind.Null ? (Slot: -1L, Done: false)
                : (Slot: s.GetProperty("slot").GetInt64(), Done: s.GetProperty("confirmationStatus").GetString() is "confirmed" or "finalized")).ToList());
            if (states.Count != part.Length) throw new HttpRequestException(Accounts.Nonsense);
            for (int i = 0; i < part.Length; i++)
            {
                var (e, s) = (part[i], states[i]);
                if (s.Slot > slot) continue; // it came after the balances
                if (s.Slot >= 0)
                {
                    if (s.Done && await ReceiptAsync(e, stop) is { } done) receipts.Add(done); else sure = false;
                    continue;
                }
                if (height < 0) { var h = await CallAsync("getBlockHeight", stop, Confirmed); height = Read(h.GetInt64); }
                // Its time is over, and it is in no block. It can never happen any more. But every server must agree, because a person who believes that would pay again.
                if (height > e.Until + 30 && ++e.Missing >= 2)
                {
                    var (found, all) = await FindAsync(e, stop);
                    if (found is { } t) receipts.Add(Receipt(e, t)); else if (all) receipts.Add(new(e, false, 0)); else sure = false;
                    continue;
                }
                sure = false;
                if (height <= e.Until && DateTimeOffset.UtcNow - e.Time > TimeSpan.FromSeconds(6) && DateTime.UtcNow - e.Offered > TimeSpan.FromSeconds(10))
                {
                    e.Offered = DateTime.UtcNow;
                    await OfferAsync(e, stop);
                }
            }
        }
        return (receipts, sure);
    }

    private static readonly object AsJson = new { encoding = "json", commitment = "confirmed", maxSupportedTransactionVersion = 0 };

    private Task<(JsonElement? Found, bool Sure)> FindAsync(EvmEntry e, CancellationToken stop) =>
        Line.SearchAsync(url => Accounts.AskAsync(http, url, "getTransaction", stop, e.Hash, AsJson), t => t.ValueKind == JsonValueKind.Object, stop);

    private async Task<Receipt?> ReceiptAsync(EvmEntry e, CancellationToken stop)
    {
        var t = await CallAsync("getTransaction", stop, e.Hash, AsJson);
        if (t.ValueKind == JsonValueKind.Object) return Receipt(e, t);
        return (await FindAsync(e, stop)).Found is { } f ? Receipt(e, f) : null;
    }

    private static Receipt Receipt(EvmEntry e, JsonElement t)
    {
        return Read(() =>
        {
            var m = t.GetProperty("meta");
            var ok = m.GetProperty("err").ValueKind == JsonValueKind.Null;
            // The wallet is the first account. What it paid besides the amount is the fee, with the cost of opening an account.
            var paid = m.GetProperty("preBalances")[0].GetInt64() - m.GetProperty("postBalances")[0].GetInt64();
            return new Receipt(e, ok, ok && e.Coin == Net.Id ? paid - e.Value : paid);
        });
    }

    /// <summary>Returns why the network refuses the payment, or null.</summary>
    private async Task<string?> OfferAsync(EvmEntry e, CancellationToken stop = default)
    {
        try { await CallAsync("sendTransaction", stop, e.Raw, new { encoding = "base64", preflightCommitment = "confirmed", maxRetries = 5 }); return null; }
        // It has the payment already, or this computer is behind the network now.
        catch (RpcException x) when (x.Code is -32005 or -32016 || x.Message.Contains("already been processed", StringComparison.OrdinalIgnoreCase)) { return null; }
        catch (RpcException x) { return x.Message; }
    }

    // ---------------------------------------------------------------- payments

    /// <summary>What an account must hold to exist. The network can change it.</summary>
    private async Task ReadRentAsync()
    {
        if (DateTime.UtcNow - _rent.Time < TimeSpan.FromMinutes(5)) return;
        var r = await Task.WhenAll(CallAsync("getMinimumBalanceForRentExemption", default, 0), CallAsync("getMinimumBalanceForRentExemption", default, 165));
        var (account, token) = Read(() => (r[0].GetInt64(), r[1].GetInt64()));
        if (account is < 0 or > MaxRent || token is < 0 or > MaxRent) throw new WalletException("The fee on Solana is not believable. The server may be broken.");
        _rent = (DateTime.UtcNow, account, token);
    }

    private static SolTransaction Build(OpenWallet w, Asset asset, string to, BigInteger value, bool opens, ulong price, byte[] blockhash)
    {
        // Enough for every payment of this kind. The network charges for the limit, not for the real work.
        SolInstruction[] budget = [SolInstruction.WorkLimit(!asset.IsToken ? 1_000u : opens ? 80_000u : 30_000u), SolInstruction.WorkPrice(price)];
        var (me, them) = (SolAddress.Bytes(w.SolAddress), SolAddress.Bytes(to));
        if (value > ulong.MaxValue) throw new WalletException("The amount is too large.");
        if (!asset.IsToken) return new(me, blockhash, [.. budget, SolInstruction.Transfer(me, them, (ulong)value)]);
        var mint = SolAddress.Bytes(asset.Contract);
        var (from, account) = (SolAddress.TokenAccount(me, mint), SolAddress.TokenAccount(them, mint));
        var send = SolInstruction.TransferToken(me, from, account, mint, (ulong)value, asset.Decimals);
        return new(me, blockhash, opens ? [.. budget, SolInstruction.OpenTokenAccount(me, account, them, mint), send] : [.. budget, send]);
    }

    /// <summary>What payments to the same accounts paid for their turn in the last minute: more than most of them.</summary>
    private async Task<ulong> PriceAsync(byte[][] accounts)
    {
        try
        {
            var r = await CallAsync("getRecentPrioritizationFees", default, (object)accounts.Select(Base58.Encode).ToArray());
            var list = Read(() => r.EnumerateArray().Select(f => f.GetProperty("prioritizationFee").GetUInt64()).Order().ToList());
            return list.Count == 0 ? MinPrice : Math.Clamp(list[list.Count * 3 / 4], MinPrice, MaxPrice);
        }
        catch (RpcException) { return MinPrice; } // not every server can say it
    }

    private async Task<(byte[] Hash, long Until)> BlockhashAsync()
    {
        var r = await CallAsync("getLatestBlockhash", default, Confirmed);
        return Read(() => (Base58.Decode(r.GetProperty("value").GetProperty("blockhash").GetString()!) is { Length: 32 } h ? h : throw new FormatException(), r.GetProperty("value").GetProperty("lastValidBlockHeight").GetInt64()));
    }

    /// <summary>Check the payment and find its fee. A null value sends everything.</summary>
    public async Task<SolPayment> PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value)
    {
        var to = SolAddress.Parse(address);
        if (to == w.SolAddress) throw new WalletException("This is the address of this same wallet.");
        if (EvmService.AssetsOf(w.Info).FirstOrDefault(a => a.Contract == to) is { } token) throw new WalletException($"This is the address of the token {token.Symbol} itself, not somebody's address. Coins sent there are lost.");
        var (me, them) = (SolAddress.Bytes(w.SolAddress), SolAddress.Bytes(to));
        byte[] mint = asset.IsToken ? SolAddress.Bytes(asset.Contract) : [];
        byte[][] asked = asset.IsToken ? [me, them, SolAddress.TokenAccount(me, mint), SolAddress.TokenAccount(them, mint)] : [me, them];
        var (_, a) = await AccountsAsync(default, asked);
        var coin = Accounts.Left(w, asset.FeeCoin, a[0]?.Coins ?? 0);
        var have = asset.IsToken ? Accounts.Left(w, asset, Tokens(a[2], me, mint)) : coin;
        Accounts.CheckAmount(asset, coin, have, value);
        if (a[1] is { } receiver && (receiver.Executable || receiver.Owner != Base58.Encode(SolAddress.SystemProgram))) throw new WalletException("This address belongs to a program, not to a person. Ask for the main address of the receiver.");
        await ReadRentAsync();
        var opens = asset.IsToken && a[3] is null;
        var blockhash = (await BlockhashAsync()).Hash;
        var price = await PriceAsync(asset.IsToken ? [asked[2], asked[3]] : [me, them]);
        var draft = Build(w, asset, to, value ?? have, opens, price, blockhash);
        var said = await CallAsync("getFeeForMessage", default, Convert.ToBase64String(draft.Message()), Confirmed);
        var fee = Read(() => said.GetProperty("value").GetInt64());
        if (fee is < 0 or > MaxFee) throw new WalletException("The fee on Solana is not believable. The server may be broken.");
        if (opens) fee += _rent.Token;
        var v = Accounts.Fit(asset, coin, have, value, fee);
        if (!asset.IsToken && a[1] is null && v < _rent.Account) throw new WalletException($"This address is new on Solana. The first payment to it must be at least {Units.Format(_rent.Account, 9)} SOL.");
        // An account that holds something must hold enough to exist.
        var rest = coin - fee - (asset.IsToken ? 0 : v);
        if (rest.Sign > 0 && rest < _rent.Account)
            throw new WalletException(asset.IsToken ? $"Not enough SOL for the network fee. {Units.Format(_rent.Account, 9)} SOL must stay in the wallet." : $"Too little would stay in the wallet: Solana wants at least {Units.Format(_rent.Account, 9)} SOL or nothing. Send a little less, or press Max.");
        return new(asset, to, v, fee, opens, price, opens ? $"The receiver has no account for {asset.Symbol} yet. Opening it costs {Units.Format(_rent.Token, 9)} SOL, which is part of the fee." : "");
    }

    /// <summary>Sign and send. Returns the signature, which is the number of the payment.</summary>
    public async Task<string> SendAsync(OpenWallet w, SolPayment p, string note)
    {
        await _sending.WaitAsync();
        try
        {
            var (blockhash, until) = await BlockhashAsync();
            if (vault.Closed) throw new WalletException("The app is locked. Nothing was sent.");
            var tx = Build(w, p.Asset, p.To, p.Value, p.Opens, p.Price, blockhash);
            byte[] raw;
            string id;
            using (var keys = vault.Keys(w.Info))
            {
                var key = keys.AccountKey(Net.Kind);
                try { (raw, id) = tx.Sign(key); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            var entry = new EvmEntry { Coin = p.Asset.Id, Net = Net.Id, Kind = EvmKind.Sent, State = EvmState.Waiting, Value = p.Value, Fee = p.MaxFee, Time = DateTimeOffset.UtcNow, To = p.To, Hash = id, Until = until, Raw = Convert.ToBase64String(raw) };
            return await Accounts.SendAsync(vault, w, entry, note, () => OfferAsync(entry));
        }
        finally { _sending.Release(); }
    }
}
