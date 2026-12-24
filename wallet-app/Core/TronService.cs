// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>A payment on Tron that is ready to sign.</summary>
public sealed record TronPayment(Asset Asset, string To, BigInteger Value, BigInteger MaxFee, long FeeLimit, string Extra) : CoinPayment(Asset, To, Value, MaxFee, Extra);

/// <summary>Balances and payments on Tron, through a server with the interface of its nodes.</summary>
public sealed class TronService(Vault vault, Func<string?> server, HttpClient http, params string[] standard) : IAccountService
{
    /// <summary>How long the network may take a payment, in milliseconds.</summary>
    private const long Life = 120_000;
    private const long MaxFeeLimit = 1000 * 1_000_000L;
    public static readonly TronNetwork Net = TronNetwork.Current;
    private readonly SemaphoreSlim _sending = new(1);
    private ServerLine Line => field ??= new(server, standard.Length > 0 ? standard : Net.Standard, CheckServerAsync);
    private (DateTime Time, long Byte, long Energy, long NewAccount, long NewAccountBytes) _prices;

    public IReadOnlyList<CoinNetwork> Networks => [Net];
    string IAccountService.Standard(CoinNetwork net) => Line.Standard;
    Task IAccountService.CheckServerAsync(CoinNetwork net, string url) => CheckServerAsync(url);
    async Task<CoinPayment> IAccountService.PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value) => await PlanAsync(w, asset, address, value);
    Task<string> IAccountService.SendAsync(OpenWallet w, CoinPayment p, string note) => SendAsync(w, (TronPayment)p, note);
    Task<TokenInfo> IAccountService.FindTokenAsync(CoinNetwork net, string contract) => FindTokenAsync(contract);

    // ---------------------------------------------------------------- the server

    private Task<JsonElement> CallAsync(string path, object body, CancellationToken stop = default) => Line.AskAsync(url => PostAsync(url, path, body, stop), stop, path == "broadcasthex");

    private async Task<JsonElement> PostAsync(string url, string path, object body, CancellationToken stop)
    {
        var r = await Accounts.PostAsync(http, $"{url}/wallet/{path}", body, stop);
        return r.TryGetProperty("Error", out var e) ? throw new RpcException(-1, Message(e)) : r;
    }

    /// <summary>Makes sure that an address is a server of this network. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public async Task CheckServerAsync(string url, CancellationToken stop = default)
    {
        EvmService.CheckUrl(url);
        var first = await PostAsync(url.TrimEnd('/'), "getblock", new { id_or_num = "0", detail = false }, stop);
        if (Text(first, "blockID").Length != 64) throw new HttpRequestException(Accounts.Nonsense);
        if (Text(first, "blockID") != Net.Genesis) throw new WalletException($"This server belongs to another network. The wallet needs one of Tron{(Net.TestName.Length > 0 ? " " + Net.TestName : "")}.");
    }

    /// <summary>Some answers have their text as hexadecimal characters.</summary>
    private static string Message(JsonElement e)
    {
        var s = e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
        if (s.Length > 0 && s.Length % 2 == 0 && s.All(char.IsAsciiHexDigit)) s = Encoding.UTF8.GetString(Convert.FromHexString(s));
        return EvmService.Clean(s, 200);
    }

    private static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static JsonElement Part(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : throw new HttpRequestException(Accounts.Nonsense);

    /// <summary>A field that the server leaves out when it is 0.</summary>
    private static long Number(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : throw new HttpRequestException(Accounts.Nonsense);
    }

    private sealed record Block(string Id, long Number, long Time);

    private async Task<Block> HeadAsync(CancellationToken stop = default)
    {
        var b = await CallAsync("getblock", new { detail = false }, stop);
        var (id, r) = (Text(b, "blockID"), Part(Part(b, "block_header"), "raw_data"));
        return id.Length == 64 && id.All(char.IsAsciiHexDigit) ? new(id, Number(r, "number"), Number(r, "timestamp")) : throw new HttpRequestException(Accounts.Nonsense);
    }

    /// <summary>Let the server try a call without sending anything.</summary>
    private async Task<JsonElement> SimulateAsync(string owner, string contract, string function, byte[] args, CancellationToken stop = default)
    {
        var r = await CallAsync("triggerconstantcontract", new { owner_address = owner, contract_address = contract, function_selector = function, parameter = Convert.ToHexStringLower(args), visible = true }, stop);
        var result = Part(r, "result");
        if (result.TryGetProperty("message", out var m)) throw new RpcException(-1, Message(m));
        return result.TryGetProperty("result", out var ok) && ok.ValueKind == JsonValueKind.True ? r : throw new RpcException(-1, "The contract does not answer.");
    }

    private async Task<byte[]> ReadContractAsync(string owner, string contract, string function, byte[] args, CancellationToken stop = default)
    {
        var r = await SimulateAsync(owner, contract, function, args, stop);
        return r.TryGetProperty("constant_result", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0 && c[0].ValueKind == JsonValueKind.String && c[0].GetString()! is var s && s.Length % 2 == 0 && s.All(char.IsAsciiHexDigit)
            ? Convert.FromHexString(s) : throw new HttpRequestException(Accounts.Nonsense);
    }

    private async Task<BigInteger> BalanceAsync(Asset a, string owner, CancellationToken stop)
    {
        if (!a.IsToken) return Number(await CallAsync("getaccount", new { address = owner, visible = true }, stop), "balance");
        var b = await ReadContractAsync(owner, a.Contract, "balanceOf(address)", TronAddress.Word(owner), stop);
        return b.Length == 32 ? new BigInteger(b, true, true) : throw new HttpRequestException(Accounts.Nonsense);
    }

    // ---------------------------------------------------------------- balances and activity

    public async Task RefreshAsync(OpenWallet w, CancellationToken stop)
    {
        if (!w.Info.Has(Net)) return;
        try { await ReadAsync(w, stop); w.NetProblems.Remove(Net.Id); w.Online.Add(Net.Id); }
        catch (Exception e) when (e is HttpRequestException or RpcException or WalletException) { w.NetProblems[Net.Id] = e.Message; w.Online.Remove(Net.Id); }
    }

    private async Task ReadAsync(OpenWallet w, CancellationToken stop)
    {
        var head = await HeadAsync(stop);
        if (head.Number < w.Info.SeenBlock.GetValueOrDefault(Net.Id)) return; // a computer of the server that is behind
        var assets = EvmService.AssetsOf(w.Info).Where(a => a.Net == Net).ToList();
        var results = await Task.WhenAll(Accounts.Waiting(w, Net).Select(e => ResultAsync(e, head, stop)));
        var now = await Task.WhenAll(assets.Select(a => BalanceAsync(a, w.TronAddress, stop)));
        stop.ThrowIfCancellationRequested();

        // Everything is read. From here to the end nothing waits, so nothing can come in between.
        // The server does not say of which block a balance is. So while a payment is on its way, a change is shown but not explained yet.
        var known = results.OfType<Receipt>().ToList();
        if (Accounts.Waiting(w, Net).Any(e => known.All(r => r.Entry != e)))
        {
            for (int i = 0; i < assets.Count; i++) w.Coins[assets[i].Id] = now[i];
            return;
        }
        w.Info.SeenBlock[Net.Id] = head.Number;
        if (Accounts.Book(w, Net, assets, now, known)) vault.Save();
    }

    /// <summary>What happened to a payment, or null while that is not certain.</summary>
    private async Task<Receipt?> ResultAsync(EvmEntry e, Block head, CancellationToken stop)
    {
        static bool Known(JsonElement i) => i.TryGetProperty("blockNumber", out _);
        var r = await CallAsync("gettransactioninfobyid", new { value = e.Hash }, stop);
        // The time for it is over, and it is in no block. It can never happen any more. But every server must agree, because a person who believes that would pay again.
        if (!Known(r) && head.Time > e.Until + 30_000)
        {
            if (++e.Missing < 2) return null;
            var (other, sure) = await Line.SearchAsync(url => PostAsync(url, "gettransactioninfobyid", new { value = e.Hash }, stop), Known, stop);
            if (other is null) return sure ? new(e, false, 0) : null;
            r = other.Value;
        }
        if (Known(r))
        {
            if (head.Number - Number(r, "blockNumber") < Net.Lag) return null;
            // Only the work of a contract has a result of its own.
            var failed = Text(r, "result") == "FAILED" || r.TryGetProperty("receipt", out var c) && Text(c, "result") is not ("" or "SUCCESS");
            return new(e, !failed, Number(r, "fee"));
        }
        e.Missing = 0;
        if (e.Raw.Length > 0 && head.Time < e.Until && DateTimeOffset.UtcNow - e.Time > TimeSpan.FromSeconds(10) && DateTime.UtcNow - e.Offered > TimeSpan.FromSeconds(20))
        {
            e.Offered = DateTime.UtcNow;
            await OfferAsync(e, stop);
        }
        return null;
    }

    /// <summary>Returns why the network refuses the payment, or null.</summary>
    private async Task<string?> OfferAsync(EvmEntry e, CancellationToken stop = default)
    {
        try
        {
            var r = await CallAsync("broadcasthex", new { transaction = e.Raw }, stop);
            if (r.TryGetProperty("result", out var ok) && ok.ValueKind == JsonValueKind.True) return null;
            var code = EvmService.Clean(Text(r, "code"), 60);
            // It has the payment already, or this computer cannot pass it on now.
            if (code is "DUP_TRANSACTION_ERROR" or "SERVER_BUSY" or "NO_CONNECTION" or "NOT_ENOUGH_EFFECTIVE_CONNECTION" or "BLOCK_UNSOLIDIFIED") return null;
            return r.TryGetProperty("message", out var m) && Message(m) is { Length: > 0 } s ? s : code.Length > 0 ? code : throw new HttpRequestException(Accounts.Nonsense);
        }
        catch (RpcException x) { return x.Message; }
    }

    // ---------------------------------------------------------------- payments

    private async Task ReadPricesAsync()
    {
        if (DateTime.UtcNow - _prices.Time < TimeSpan.FromMinutes(5)) return;
        var r = await CallAsync("getchainparameters", new { });
        if (!r.TryGetProperty("chainParameter", out var list) || list.ValueKind != JsonValueKind.Array) throw new HttpRequestException(Accounts.Nonsense);
        long Of(string name) => list.EnumerateArray().Where(p => Text(p, "key") == name).Select(p => Number(p, "value")).FirstOrDefault();
        var (bytes, energy, open, openBytes) = (Of("getTransactionFee"), Of("getEnergyFee"), Of("getCreateNewAccountFeeInSystemContract"), Of("getCreateAccountFee"));
        // At most ten times of what they are today.
        if (bytes is <= 0 or > 10_000 || energy is <= 0 or > 4_200 || open > 10_000_000 || openBytes > 1_000_000) throw new WalletException("The fee on Tron is not believable. The server may be broken.");
        _prices = (DateTime.UtcNow, bytes, energy, open, openBytes);
    }

    /// <summary>Check the payment and find its fee. A null value sends everything.</summary>
    public async Task<TronPayment> PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value)
    {
        var to = TronAddress.Parse(address);
        if (to == w.TronAddress) throw new WalletException("This is the address of this same wallet.");
        if (EvmService.AssetsOf(w.Info).FirstOrDefault(a => a.Contract == to) is { } token) throw new WalletException($"This is the contract of {token.Symbol}, not somebody's address. Coins sent there are lost.");
        var trx = asset.FeeCoin;
        var balances = await Task.WhenAll((asset.IsToken ? new[] { trx, asset } : [trx]).Select(a => BalanceAsync(a, w.TronAddress, default)));
        var (coin, have) = (Accounts.Left(w, trx, balances[0]), Accounts.Left(w, asset, balances[^1]));
        Accounts.CheckAmount(asset, coin, have, value);
        await ReadPricesAsync();
        var receiver = await CallAsync("getaccount", new { address = to, visible = true });
        if (Text(receiver, "type") == "Contract") throw new WalletException("This is the address of a contract, not of a person. This wallet does not send there.");
        var mine = await CallAsync("getaccountresource", new { address = w.TronAddress, visible = true });
        // Every account can send a little for free each day. What still waits uses some of that too.
        var busy = 400 * Accounts.Waiting(w, Net).Count;
        var (free, staked) = (Number(mine, "freeNetLimit") - Number(mine, "freeNetUsed") - busy, Number(mine, "NetLimit") - Number(mine, "NetUsed") - busy);
        var amount = value ?? have;
        if (!asset.IsToken)
        {
            if (amount > long.MaxValue) throw new WalletException("The amount is too large.");
            var size = Draft(w, to, (long)amount, [], 0).Bandwidth();
            var isNew = !receiver.TryGetProperty("address", out _);
            var fee = isNew ? _prices.NewAccount + (staked >= size ? 0 : _prices.NewAccountBytes) : free >= size || staked >= size ? 0 : size * _prices.Byte;
            return new(asset, to, Accounts.Fit(asset, coin, have, value, fee), fee, 0, isNew ? "This address is new on Tron. The network charges this fee once to open it."
                : fee == 0 ? "Tron gives every account a few free payments each day." : "");
        }
        long energy;
        try { energy = Number(await SimulateAsync(w.TronAddress, asset.Contract, "transfer(address,uint256)", TronTransaction.Transfer(to, amount)[4..]), "energy_used"); }
        catch (RpcException e) { throw new WalletException($"The network would refuse this payment. ({e.Message})"); }
        if (energy is <= 0 or > MaxFeeLimit) throw new WalletException("The fee on Tron is not believable. The server may be broken.");
        energy += energy / 5; // the price of a busy contract can go up a little before its turn comes
        var limit = energy * _prices.Energy;
        if (limit > MaxFeeLimit) throw new WalletException("The fee on Tron is not believable. The server may be broken.");
        var bytes = Draft(w, asset.Contract, 0, TronTransaction.Transfer(to, amount), limit).Bandwidth();
        var own = Math.Max(0, Number(mine, "EnergyLimit") - Number(mine, "EnergyUsed"));
        var most = Math.Max(0, energy - own) * _prices.Energy + (free >= bytes || staked >= bytes ? 0 : bytes * _prices.Byte);
        return new(asset, to, Accounts.Fit(asset, coin, have, value, most), most, limit, "");
    }

    /// <summary>Only for its size.</summary>
    private static TronTransaction Draft(OpenWallet w, string to, long value, byte[] data, long limit) =>
        new([.. Enumerable.Repeat((byte)1, 10)], 1_800_000_000_000, 1_800_000_000_000, TronAddress.Bytes(w.TronAddress), TronAddress.Bytes(to), value, data, limit);

    /// <summary>Sign and send. Returns the transaction id.</summary>
    public async Task<string> SendAsync(OpenWallet w, TronPayment p, string note)
    {
        await _sending.WaitAsync();
        try
        {
            var head = await HeadAsync();
            if (vault.Closed) throw new WalletException("The app is locked. Nothing was sent.");
            var token = p.Asset.IsToken;
            var tx = new TronTransaction(TronTransaction.RefOf(head.Id), head.Time + Life, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TronAddress.Bytes(w.TronAddress), TronAddress.Bytes(token ? p.Asset.Contract : p.To),
                token ? 0 : (long)p.Value, token ? TronTransaction.Transfer(p.To, p.Value) : [], p.FeeLimit);
            byte[] raw;
            using (var keys = vault.Keys(w.Info))
            {
                var key = keys.AccountKey(Net.Kind);
                try { raw = tx.Sign(key); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            var entry = new EvmEntry { Coin = p.Asset.Id, Net = Net.Id, Kind = EvmKind.Sent, State = EvmState.Waiting, Value = p.Value, Fee = p.MaxFee, Time = DateTimeOffset.UtcNow, To = p.To, Hash = Convert.ToHexStringLower(tx.Hash()), Until = tx.Expiration, Raw = Convert.ToHexStringLower(raw) };
            return await Accounts.SendAsync(vault, w, entry, note, () => OfferAsync(entry));
        }
        finally { _sending.Release(); }
    }

    /// <summary>Ask the network about a token.</summary>
    public async Task<TokenInfo> FindTokenAsync(string contract)
    {
        var a = TronAddress.Parse(contract);
        try
        {
            var symbol = EvmService.Clean(EvmService.Text(await ReadContractAsync(a, a, "symbol()", [])), 11);
            var name = EvmService.Clean(EvmService.Text(await ReadContractAsync(a, a, "name()", [])), 24);
            var decimals = new BigInteger(await ReadContractAsync(a, a, "decimals()", []), true, true);
            if (symbol.Length == 0 || decimals > 36) throw new FormatException();
            return new(Net.Id, a, name.Length == 0 ? symbol : name, symbol, (int)decimals);
        }
        catch (Exception e) when (e is RpcException or FormatException or ArgumentException or OverflowException) { throw new WalletException("There is no token at this address on Tron."); }
    }
}
