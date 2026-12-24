// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bitgem.Wallet;

/// <summary>Sent and Received are payments. Found: it was there when the app looked for the first time. Outside: sent by another app with the same key.</summary>
public enum EvmKind { Sent, Received, Found, Outside }
public enum EvmState { Waiting, Done, Failed }

/// <summary>One line of activity on a network where a wallet has one address with a balance.</summary>
public sealed class EvmEntry
{
    public string Coin { get; set; } = "";
    public string Net { get; set; } = "";
    public EvmKind Kind { get; set; }
    public EvmState State { get; set; } = EvmState.Done;
    public BigInteger Value { get; set; }
    /// <summary>In the coin of the network. The highest possible fee until the payment is in a block.</summary>
    public BigInteger Fee { get; set; }
    public DateTimeOffset Time { get; set; }
    public string To { get; set; } = "";
    public string Hash { get; set; } = "";
    public ulong Nonce { get; set; }
    /// <summary>Tron: the time in milliseconds, Solana: the block, after which the network does not take it any more.</summary>
    public long Until { get; set; }
    /// <summary>The signed payment, to offer it again when the network lost it. Empty once it is in a block.</summary>
    public string Raw { get; set; } = "";
    [JsonIgnore] public DateTime Offered { get; set; }
    /// <summary>How many times in a row its number was used up but no receipt came.</summary>
    [JsonIgnore] public int Missing { get; set; }
    /// <summary>A server that could know more about it did not answer.</summary>
    [JsonIgnore] public bool Unsure { get; set; }
}

/// <summary>A payment that is ready to sign.</summary>
public sealed record EvmPayment(Asset Asset, string To, BigInteger Value, BigInteger MaxFee, ulong Gas, BigInteger MaxFeePerGas, BigInteger Tip) : CoinPayment(Asset, To, Value, MaxFee, "");

/// <summary>Balances and payments on Ethereum type networks, through a public server for each. The server sees the address, never a key.
/// Everything runs on the thread that calls, which must have a queue of its own like the thread of a window.</summary>
/// <param name="serverOf">The server for a network, or null for the standard one.</param>
/// <param name="standard">Only for tests: other servers than the standard ones.</param>
public sealed class EvmService(Vault vault, Func<EvmNetwork, string?> serverOf, HttpClient http, Func<EvmNetwork, string[]>? standard = null) : IAccountService
{
    private const ulong MaxGas = 2_000_000;
    private readonly Dictionary<string, ServerLine> _lines = [];
    private readonly SemaphoreSlim _sending = new(1);

    public static HttpClient Http(string? proxy = null, int most = 2_000_000) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5), Proxy = proxy is null ? null : new WebProxy(proxy), UseProxy = proxy is not null, ConnectCallback = ConnectAsync })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = most,
    };

    /// <summary>
    /// The addresses of a server in random order (IPv4 first), so that a new try reaches another computer of it.
    /// 22 Dec 2026: 2 of the 8 computers of mempool.space cut every connection from an Indonesian provider, and the first one in the list was one of them.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext c, CancellationToken stop)
    {
        var all = await Dns.GetHostAddressesAsync(c.DnsEndPoint.Host, stop);
        Exception? last = null;
        foreach (var ip in all.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).ThenBy(_ => Random.Shared.Next()))
        {
            var s = new System.Net.Sockets.Socket(ip.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var quick = CancellationTokenSource.CreateLinkedTokenSource(stop);
                quick.CancelAfter(TimeSpan.FromSeconds(5));
                await s.ConnectAsync(ip, c.DnsEndPoint.Port, quick.Token);
                return new System.Net.Sockets.NetworkStream(s, true);
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException && !stop.IsCancellationRequested) { s.Dispose(); last = e; }
        }
        throw last ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
    }

    /// <summary>The coins of a wallet, tokens added by the person last.</summary>
    public static IReadOnlyList<Asset> AssetsOf(WalletInfo w) =>
        [.. Asset.BuiltIn.Where(a => a.IsGem ? w.HasGem : a.IsBitcoin ? w.HasBtc : w.Has(a.Net!)), .. w.Tokens.Where(t => AllNetworks.Find(t.Net) is { } n && w.Has(n)).Select(AssetOf)];
    private static Asset AssetOf(TokenInfo t) => new(Asset.TokenId(t.Net, t.Contract), t.Name, t.Symbol, t.Decimals, AllNetworks.Find(t.Net), t.Contract, true, true);

    /// <summary>Coins for the Home page: what the person chose, or else the usual ones and everything with a balance.</summary>
    public static bool IsShown(OpenWallet w, Asset a) => a.IsGem || (w.Info.Shown.TryGetValue(a.Id, out var on) ? on : a.Shown || w.Coins.GetValueOrDefault(a.Id).Sign > 0);

    public IReadOnlyList<CoinNetwork> Networks => EvmNetwork.All;
    public string Standard(CoinNetwork net) => LineOf((EvmNetwork)net).Standard;
    Task IAccountService.CheckServerAsync(CoinNetwork net, string url) => CheckServerAsync((EvmNetwork)net, url);
    async Task<CoinPayment> IAccountService.PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value) => await PlanAsync(w, asset, address, value);
    Task<string> IAccountService.SendAsync(OpenWallet w, CoinPayment p, string note) => SendAsync(w, (EvmPayment)p, note);
    Task<TokenInfo> IAccountService.FindTokenAsync(CoinNetwork net, string contract) => FindTokenAsync((EvmNetwork)net, contract);

    // ---------------------------------------------------------------- the server

    private ServerLine LineOf(EvmNetwork net) => _lines.TryGetValue(net.Id, out var l) ? l : _lines[net.Id] = new(() => serverOf(net), standard?.Invoke(net) ?? net.Standard, (url, stop) => CheckServerAsync(net, url, stop));

    private Task<JsonElement> CallAsync(EvmNetwork net, string method, CancellationToken stop, params object[] args) =>
        LineOf(net).AskAsync(url => PostAsync(url, method, stop, args), stop, method == "eth_sendRawTransaction");

    internal static void CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !(u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)) throw new WalletException("The address of a server starts with https://");
    }

    /// <summary>Makes sure that an address is a server of this network. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public async Task CheckServerAsync(EvmNetwork net, string url, CancellationToken stop = default)
    {
        CheckUrl(url);
        var id = Number(await PostAsync(url, "eth_chainId", stop));
        if (id != net.ChainId) throw new WalletException($"This server belongs to another network (number {id}). {net.Name} needs number {net.ChainId}.");
    }

    private Task<JsonElement> PostAsync(string url, string method, CancellationToken stop, params object[] args) => Accounts.AskAsync(http, url, method, stop, args);

    private static BigInteger Number(JsonElement e)
    {
        var s = e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
        if (s.StartsWith("0x") && s.Length <= 66 && BigInteger.TryParse("0" + s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)) return v;
        throw new HttpRequestException("The server gave an answer that makes no sense.");
    }

    private static string Hex(BigInteger v) => "0x" + (v.IsZero ? "0" : v.ToString("x", CultureInfo.InvariantCulture).TrimStart('0'));
    private static string Hex(byte[] b) => "0x" + Convert.ToHexStringLower(b);
    /// <summary>Text from outside: only plain characters, and not too much.</summary>
    internal static string Clean(string s, int max) { s = string.Concat(s.Where(c => c is >= ' ' and <= '~')).Trim(); return s.Length > max ? s[..max] : s; }

    private async Task<BigInteger> BalanceAsync(Asset a, string owner, string block, CancellationToken stop) => a.IsToken
        ? Number(await CallAsync((EvmNetwork)a.Net!, "eth_call", stop, new { to = a.Contract, data = Hex([0x70, 0xa0, 0x82, 0x31, .. EvmTransaction.Word(new BigInteger(Convert.FromHexString(owner[2..]), true, true))]) }, block))
        : Number(await CallAsync((EvmNetwork)a.Net!, "eth_getBalance", stop, owner, block));

    // ---------------------------------------------------------------- balances and activity

    /// <summary>Read everything of one wallet. A network that does not answer does not stop the others.</summary>
    public Task RefreshAsync(OpenWallet w, CancellationToken stop) => !w.Info.HasEvm ? Task.CompletedTask : Task.WhenAll(EvmNetwork.All.Select(async net =>
    {
        try { await RefreshAsync(w, net, stop); w.NetProblems.Remove(net.Id); w.Online.Add(net.Id); }
        catch (Exception e) when (e is HttpRequestException or RpcException or WalletException) { w.NetProblems[net.Id] = e.Message; w.Online.Remove(net.Id); }
    }));

    private async Task RefreshAsync(OpenWallet w, EvmNetwork net, CancellationToken stop)
    {
        var head = (long)Number(await CallAsync(net, "eth_blockNumber", stop)) - net.Lag;
        if (head < w.Info.SeenBlock.GetValueOrDefault(net.Id)) return; // a computer of the server that is behind
        var block = Hex(head);
        var assets = AssetsOf(w.Info).Where(a => a.Net == net).ToList();
        var balances = Task.WhenAll(assets.Select(a => BalanceAsync(a, w.EvmAddress, block, stop)));
        var nonce = CallAsync(net, "eth_getTransactionCount", stop, w.EvmAddress, block);
        var receipts = await Task.WhenAll(w.Info.Evm.Where(e => e.Net == net.Id && e.State == EvmState.Waiting).ToList().Select(e => ReceiptAsync(net, e, head, stop)));
        var next = (ulong)Number(await nonce);
        var now = await balances;
        stop.ThrowIfCancellationRequested();

        // Everything is read. From here to the end nothing waits, so nothing can come in between.
        var changed = Accounts.Book(w, net, assets, now, [.. receipts.OfType<Receipt>()]);
        foreach (var e in w.Info.Evm.Where(e => e.Net == net.Id && e.State == EvmState.Waiting && e.Nonce < next && !receipts.Any(r => r?.Entry == e) && !e.Unsure && ++e.Missing >= 5))
        {
            // Another payment took its place, so this one can never happen.
            (e.State, e.Fee, e.Raw) = (EvmState.Failed, 0, "");
            changed = true;
        }
        w.Info.SeenBlock[net.Id] = head;
        if (changed) vault.Save();
    }

    private async Task<Receipt?> ReceiptAsync(EvmNetwork net, EvmEntry e, long head, CancellationToken stop)
    {
        var r = await CallAsync(net, "eth_getTransactionReceipt", stop, e.Hash);
        e.Unsure = false;
        if (r.ValueKind != JsonValueKind.Object && e.Missing >= 4)
        {
            // Before it is called failed, every server must agree. A person who believes that would pay again.
            var (other, sure) = await LineOf(net).SearchAsync(url => PostAsync(url, "eth_getTransactionReceipt", stop, e.Hash), x => x.ValueKind == JsonValueKind.Object, stop);
            (r, e.Unsure) = (other ?? r, !sure);
        }
        if (r.ValueKind == JsonValueKind.Object)
        {
            if (!r.TryGetProperty("blockNumber", out var b) || Number(b) > head) return null;
            var fee = Number(r.GetProperty("gasUsed")) * Number(r.GetProperty("effectiveGasPrice"));
            if (net.HasL1Fee && r.TryGetProperty("l1Fee", out var l1)) fee += Number(l1);
            return new(e, Number(r.GetProperty("status")) == 1, fee);
        }
        // Networks forget payments that wait too long, for example when the fee was too low.
        if (e.Raw.Length > 0 && DateTimeOffset.UtcNow - e.Time > TimeSpan.FromSeconds(60) && DateTime.UtcNow - e.Offered > TimeSpan.FromMinutes(2))
        {
            e.Offered = DateTime.UtcNow;
            try { await CallAsync(net, "eth_sendRawTransaction", stop, e.Raw); } catch (RpcException) { } // it is still known
        }
        return null;
    }

    // ---------------------------------------------------------------- payments

    /// <summary>What a wallet can send now, without what is on its way out.</summary>
    private async Task<BigInteger> SpendableAsync(OpenWallet w, Asset a, CancellationToken stop)
    {
        return Accounts.Left(w, a, await BalanceAsync(a, w.EvmAddress, "latest", stop));
    }

    /// <summary>Check the payment and find its fee. A null value sends everything.</summary>
    public async Task<EvmPayment> PlanAsync(OpenWallet w, Asset asset, string address, BigInteger? value, CancellationToken stop = default)
    {
        var net = (EvmNetwork)asset.Net!;
        var to = EvmAddress.Parse(address);
        if (to == w.EvmAddress) throw new WalletException("This is the address of this same wallet.");
        if (AssetsOf(w.Info).FirstOrDefault(a => a.Contract.Equals(to, StringComparison.OrdinalIgnoreCase)) is { } token) throw new WalletException($"This is the contract of {token.Symbol}, not somebody's address. Coins sent there are lost.");
        var coin = await SpendableAsync(w, asset.FeeCoin, stop);
        var have = asset.IsToken ? await SpendableAsync(w, asset, stop) : coin;
        if (have.IsZero) throw new WalletException($"There is no {asset.Symbol} on {net.Name} in this wallet yet.");
        if (value > have) throw new WalletException($"Not enough {asset.Symbol}. You have {Units.Format(have, asset.Decimals)}.");
        if (coin.IsZero) throw Accounts.NoCoinForFee(net);

        var tip = BigInteger.Max(Number(await CallAsync(net, "eth_maxPriorityFeePerGas", stop)), 1_000_000); // almost nothing would wait too long
        var newest = await CallAsync(net, "eth_getBlockByNumber", stop, "latest", false);
        var price = newest.TryGetProperty("baseFeePerGas", out var b) ? Number(b) * 2 + tip : throw new WalletException($"This server does not know the fees of {net.Name}.");
        if (price > net.MaxGwei * BigInteger.Pow(10, 9)) throw new WalletException($"The fee on {net.Name} is not believable. The server may be broken.");
        // The value does not matter for the work a payment takes, but it must be there for the estimate.
        var try1 = asset.IsToken ? value ?? have : value ?? 1;
        ulong gas;
        try { gas = (ulong)BigInteger.Min(Number(await CallAsync(net, "eth_estimateGas", stop, Request(w, asset, to, try1))), MaxGas + 1); }
        catch (RpcException e) { throw new WalletException(e.Message.Contains("insufficient funds", StringComparison.OrdinalIgnoreCase) ? NotEnoughForFee(net, coin) : $"The network would refuse this payment. ({e.Message})"); }
        if (gas != 21000) gas += gas / 4; // a contract can need a little more when its turn comes
        if (gas > MaxGas) throw new WalletException("The receiver is a contract that needs too much work. This wallet does not send to it.");
        var fee = gas * price;
        if (net.HasL1Fee)
        {
            var l1 = Number(await CallAsync(net, "eth_call", stop, new { to = "0x420000000000000000000000000000000000000F", data = Hex([0xf1, 0xc7, 0xa5, 0x8b, .. EvmTransaction.Word(250)]) }, "latest"));
            fee += l1 * 3 / 2;
        }
        if (asset.IsToken)
        {
            if (fee > coin) throw new WalletException(NotEnoughForFee(net, coin, fee));
            return new(asset, to, value ?? have, fee, gas, price, tip);
        }
        if (value is null && fee >= coin) throw new WalletException("The balance is smaller than the network fee.");
        var v = value ?? coin - fee;
        if (v + fee > coin) throw new WalletException($"Not enough {asset.Symbol}. With the network fee this needs up to {Units.Format(v + fee, 18)} {asset.Symbol}.");
        return new(asset, to, v, fee, gas, price, tip);
    }

    private static string NotEnoughForFee(EvmNetwork net, BigInteger coin, BigInteger? fee = null) =>
        $"Not enough {net.Symbol} for the network fee. You have {Units.Short(coin, 18)} {net.Symbol} on {net.Name}{(fee is { } f ? $", and it can take up to {Units.Format(f, 18)}" : "")}.";

    private static object Request(OpenWallet w, Asset a, string to, BigInteger value) => a.IsToken
        ? new { from = w.EvmAddress, to = a.Contract, value = "0x0", data = Hex(EvmTransaction.Transfer(to, value)) }
        : new { from = w.EvmAddress, to, value = Hex(value), data = "0x" };

    /// <summary>Sign and send. Returns the transaction id.</summary>
    public async Task<string> SendAsync(OpenWallet w, EvmPayment p, string note)
    {
        var net = (EvmNetwork)p.Asset.Net!;
        await _sending.WaitAsync();
        try
        {
            var nonce = (ulong)Number(await CallAsync(net, "eth_getTransactionCount", default, w.EvmAddress, "pending"));
            foreach (var e in w.Info.Evm.Where(e => e.Net == net.Id && e.State == EvmState.Waiting)) nonce = Math.Max(nonce, e.Nonce + 1);
            if (vault.Closed) throw new WalletException("The app is locked. Nothing was sent.");
            byte[] raw;
            using (var keys = vault.Keys(w.Info))
            {
                var key = keys.EvmKey();
                var tx = new EvmTransaction(net.ChainId, nonce, p.Tip, p.MaxFeePerGas, p.Gas, p.Asset.IsToken ? p.Asset.Contract : p.To, p.Asset.IsToken ? 0 : p.Value, p.Asset.IsToken ? EvmTransaction.Transfer(p.To, p.Value) : []);
                try { raw = tx.Sign(key); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            var entry = new EvmEntry { Coin = p.Asset.Id, Net = net.Id, Kind = EvmKind.Sent, State = EvmState.Waiting, Value = p.Value, Fee = p.MaxFee, Time = DateTimeOffset.UtcNow, To = p.To, Hash = Hex(Secp256k1.Keccak(raw)), Nonce = nonce, Raw = Hex(raw) };
            // Remember it first. If the connection breaks now, nobody knows whether the payment arrived, and it must not be paid twice.
            w.Info.Evm.Add(entry);
            if (note.Trim().Length > 0) w.Info.Notes[entry.Hash] = note.Trim();
            try { vault.Save(); }
            catch { Forget(); throw; }
            try { await CallAsync(net, "eth_sendRawTransaction", default, entry.Raw); }
            catch (RpcException e) when (!e.Message.Contains("already known", StringComparison.OrdinalIgnoreCase))
            {
                Forget();
                vault.Save();
                throw new WalletException($"The network did not accept the payment, and nothing was sent. ({e.Message})");
            }
            catch (HttpRequestException) { } // it is offered again until the network has it
            return entry.Hash;

            void Forget() { w.Info.Evm.Remove(entry); w.Info.Notes.Remove(entry.Hash); }
        }
        finally { _sending.Release(); }
    }

    // ---------------------------------------------------------------- other tokens

    /// <summary>Ask the network about a token.</summary>
    public async Task<TokenInfo> FindTokenAsync(EvmNetwork net, string contract)
    {
        var a = EvmAddress.Parse(contract);
        async Task<byte[]> Ask(string selector)
        {
            var s = (await CallAsync(net, "eth_call", default, new { to = a, data = selector }, "latest")).GetString() ?? "0x";
            return Convert.FromHexString(s.StartsWith("0x") ? s[2..] : s);
        }
        try
        {
            var symbol = Clean(Text(await Ask("0x95d89b41")), 11);
            var name = Clean(Text(await Ask("0x06fdde03")), 24);
            var decimals = new BigInteger(await Ask("0x313ce567"), true, true);
            if (symbol.Length == 0 || decimals > 36) throw new FormatException();
            return new(net.Id, a, name.Length == 0 ? symbol : name, symbol, (int)decimals);
        }
        catch (Exception e) when (e is RpcException or FormatException or ArgumentException or OverflowException) { throw new WalletException($"There is no token at this address on {net.Name}."); }
    }

    /// <summary>Text as contracts give it: with its place and length, or as 32 bytes in old ones.</summary>
    internal static string Text(byte[] b)
    {
        if (b.Length == 32) return Encoding.UTF8.GetString(b).TrimEnd('\0');
        if (b.Length < 64) return "";
        var length = new BigInteger(b.AsSpan(32, 32), true, true);
        return length > b.Length - 64 ? "" : Encoding.UTF8.GetString(b, 64, (int)length);
    }

    public Asset AddToken(OpenWallet w, TokenInfo t)
    {
        var id = Asset.TokenId(t.Net, t.Contract);
        if (AssetsOf(w.Info).FirstOrDefault(a => a.Id == id) is { } known)
        {
            if (IsShown(w, known)) throw new WalletException($"{known.Symbol} on {known.NetworkName} is already in the list.");
        }
        else w.Info.Tokens.Add(t);
        Show(w, id, true);
        return AssetsOf(w.Info).First(a => a.Id == id);
    }

    public void Show(OpenWallet w, string id, bool on) { w.Info.Shown[id] = on; vault.Save(); }
}
