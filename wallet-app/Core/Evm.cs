// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Numerics;
using System.Text;

namespace Bitgem.Wallet;

/// <summary>A network where a wallet has one address with a balance. Bitcoin and Bitgem work with single coins instead.</summary>
/// <param name="Symbol">The coin that pays the fees, with <paramref name="Decimals"/>.</param>
/// <param name="Backup">Another server, for when the first does not answer.</param>
/// <param name="TestName">The name of a test network. Empty for a real one.</param>
public abstract record CoinNetwork(string Id, string Name, string Symbol, string CoinName, int Decimals, string Server, string Backup, string TestName)
{
    internal string[] Standard => [Server, Backup];
    /// <summary>What keys and addresses it uses, see <see cref="AddressKind"/>.</summary>
    public abstract string Kind { get; }
}

public static class AllNetworks
{
    /// <summary>All but Bitgem and Bitcoin, in the order of the lists.</summary>
    public static readonly CoinNetwork[] All = [.. EvmNetwork.All, SolNetwork.Current, TronNetwork.Current];
    public static CoinNetwork? Find(string id) => All.FirstOrDefault(n => n.Id == id);
}

/// <summary>A network of the Ethereum type. All of them share one kind of key, address and transaction.</summary>
/// <param name="Lag">Blocks to stay behind the newest one, because a public server is many computers that are not equally fast.</param>
/// <param name="HasL1Fee">The network also charges for writing to Ethereum.</param>
/// <param name="MaxGwei">A price above this is not believed. It is far more than each network ever costs for long.</param>
public sealed record EvmNetwork(string Id, string Name, long ChainId, string Symbol, string CoinName, string Server, string Backup, int Lag, bool HasL1Fee, int MaxGwei, string TestName = "") : CoinNetwork(Id, Name, Symbol, CoinName, 18, Server, Backup, TestName)
{
    public override string Kind => AddressKind.Evm;
    public static readonly EvmNetwork[] All =
    [
        new("eth", "Ethereum", 1, "ETH", "Ethereum", "https://ethereum-rpc.publicnode.com", "https://eth.drpc.org", 1, false, 2000),
        new("bsc", "BNB Chain", 56, "BNB", "BNB", "https://bsc-rpc.publicnode.com", "https://bsc-dataseed.bnbchain.org", 6, false, 200),
        new("pol", "Polygon", 137, "POL", "Polygon", "https://polygon-bor-rpc.publicnode.com", "https://polygon.drpc.org", 3, false, 20_000),
        new("base", "Base", 8453, "ETH", "Ethereum", "https://base-rpc.publicnode.com", "https://mainnet.base.org", 3, true, 200),
    ];
}

/// <summary>Something a wallet can hold: GEM, the coin of another network, or a token on it.</summary>
/// <param name="Contract">Empty for GEM and for the coin of a network.</param>
/// <param name="Shown">On the Home page from the start, also when there is nothing.</param>
public sealed record Asset(string Id, string Name, string Symbol, int Decimals, CoinNetwork? Net, string Contract = "", bool Shown = true, bool Custom = false)
{
    public static readonly Asset Gem = new("gem", "Bitgem", "GEM", 8, null);
    public static readonly Asset Bitcoin = new(BtcNetwork.Id, BtcNetwork.Name, "BTC", 8, null);
    public static readonly Asset[] BuiltIn =
    [
        Gem, Bitcoin, Coin("eth"), Coin("bsc"), Coin("sol"), Coin("trx"), Coin("pol"), Coin("base"),
        Token("eth", "Tether USD", "USDT", 6, "0xdAC17F958D2ee523a2206206994597C13D831ec7"),
        Token("bsc", "Tether USD", "USDT", 18, "0x55d398326f99059fF775485246999027B3197955"),
        Token("trx", "Tether USD", "USDT", 6, "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t"),
        Token("sol", "Tether USD", "USDT", 6, "Es9vMFrzaCERmJfrF4H2FYD4KCoNkY11McCe8BenwNYB", false),
        Token("eth", "USD Coin", "USDC", 6, "0xA0b86991c6218b36c1d19D4a2e9Eb0cE3606eB48"),
        Token("bsc", "USD Coin", "USDC", 18, "0x8AC76a51cc950d9822D68b83fE1Ad97B32Cd580d", false),
        Token("pol", "USD Coin", "USDC", 6, "0x3c499c542cEF5E3811e1192ce70d8cC03d5c3359", false),
        Token("base", "USD Coin", "USDC", 6, "0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913"),
        Token("sol", "USD Coin", "USDC", 6, "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", false),
        Token("trx", "USD Coin", "USDC", 6, "TEkxiTehnzSmSe2XqrBj4w32RUN966rdz8", false),
    ];

    private static Asset Coin(string net) { var n = AllNetworks.Find(net)!; return new(net, n.CoinName, n.Symbol, n.Decimals, n); }
    private static Asset Token(string net, string name, string symbol, int decimals, string contract, bool shown = true) =>
        new(TokenId(net, contract), name, symbol, decimals, AllNetworks.Find(net), contract, shown);
    public static string TokenId(string net, string contract) => $"{net}/{(contract.StartsWith("0x") ? contract.ToLowerInvariant() : contract)}";

    public bool IsGem => Id == Gem.Id;
    public bool IsBitcoin => Id == BtcNetwork.Id;
    /// <summary>"gem", "btc" or the short name of another network.</summary>
    public string NetId => Net?.Id ?? Id;
    /// <summary>What keys and addresses it uses, see <see cref="AddressKind"/>.</summary>
    public string Kind => Net?.Kind ?? Id;
    public string TestName => Net?.TestName ?? (IsBitcoin ? BtcNetwork.Current.TestName : "");
    public bool IsToken => Contract.Length > 0;
    public string NetworkName => Net?.Name ?? Name;
    public string FeeSymbol => Net?.Symbol ?? Symbol;
    public Asset FeeCoin => Net is null ? this : BuiltIn.First(a => a.Id == Net.Id);
}

/// <summary>Amounts with any number of decimals, as whole numbers of the smallest unit.</summary>
public static class Units
{
    /// <summary>All decimals that matter, but at least two.</summary>
    public static string Format(BigInteger v, int decimals)
    {
        var s = BigInteger.Abs(v).ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        var whole = BigInteger.Parse(s[..^decimals], CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture);
        var rest = s[^decimals..].TrimEnd('0');
        if (decimals == 0) (whole, rest) = (BigInteger.Abs(v).ToString("N0", CultureInfo.InvariantCulture), "");
        return $"{(v.Sign < 0 ? "-" : "")}{whole}{(decimals == 0 ? "" : "." + rest.PadRight(Math.Min(2, decimals), '0'))}";
    }

    /// <summary>For lists: at most six decimals, rounded down. Something very small does not look like nothing.</summary>
    /// <param name="up">Rounded up instead, for a fee that is a limit.</param>
    public static string Short(BigInteger v, int decimals, bool up = false)
    {
        if (decimals <= 8 || v.IsZero) return Format(v, decimals);
        var step = BigInteger.Pow(10, decimals - 6);
        return v < step ? "< 0.000001" : Format((v + (up ? step - 1 : 0)) / step * step, decimals);
    }

    public static BigInteger Parse(string text, Asset asset)
    {
        var t = text.Trim();
        if (t.Contains(',')) throw new WalletException("Use a point for decimals and no commas, for example 1250.5");
        var parts = t.Split('.');
        if (t.Length is 0 or > 60 || parts.Length > 2 || parts.Any(p => p.Any(c => !char.IsAsciiDigit(c))) || parts.All(p => p.Length == 0)) throw new WalletException("Enter an amount, for example 10 or 0.25");
        var rest = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
        if (rest.Length > asset.Decimals) throw new WalletException($"{asset.Symbol} on {asset.NetworkName} has at most {asset.Decimals} decimals.");
        var v = BigInteger.Parse("0" + parts[0] + rest.PadRight(asset.Decimals, '0'), CultureInfo.InvariantCulture);
        return v.IsZero ? throw new WalletException("Enter an amount, for example 10 or 0.25") : v;
    }
}

/// <summary>Addresses of Ethereum type networks: 0x and 40 characters, where the capital letters are a check on typing mistakes (EIP-55).</summary>
public static class EvmAddress
{
    public static string FromKey(ReadOnlySpan<byte> secret) => FromPublic(Secp256k1.PublicKey(secret));
    public static string FromPublic(ReadOnlySpan<byte> pub65) => WithCheck(Convert.ToHexStringLower(Secp256k1.Keccak(pub65[1..])[12..]));

    private static string WithCheck(string hex40)
    {
        var hash = Convert.ToHexStringLower(Secp256k1.Keccak(Encoding.ASCII.GetBytes(hex40)));
        return "0x" + string.Concat(hex40.Select((c, i) => hash[i] >= '8' ? char.ToUpperInvariant(c) : c));
    }

    /// <summary>The address with its check. <paramref name="hadCheck"/> is false when it was written without capital letters.</summary>
    public static string Parse(string text, out bool hadCheck)
    {
        var a = text.Trim();
        if (a.Length == 0) throw new WalletException("Enter an address.");
        if (AddressKind.Of(a) is { } kind and not AddressKind.Evm) throw new WalletException($"This is {AddressKind.Name(kind)} address, not one of this network.");
        if (!a.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) throw new WalletException("An address of this network starts with 0x.");
        var hex = a[2..];
        if (hex.Any(c => !char.IsAsciiHexDigit(c))) throw new WalletException("There is a character in the address that cannot be there.");
        if (hex.Length != 40) throw new WalletException($"An address has 42 characters. There are {a.Length} now.");
        var right = WithCheck(hex.ToLowerInvariant());
        hadCheck = hex != hex.ToLowerInvariant() && hex != hex.ToUpperInvariant();
        if (hadCheck && right[2..] != hex) throw new WalletException("There is a typing mistake in the address.");
        if (hex.All(c => c == '0')) throw new WalletException("Nobody owns this address. Coins sent there are lost.");
        return right;
    }

    public static string Parse(string text) => Parse(text, out _);
}

/// <summary>Recognize the kind of an address, to say what is wrong when it is used on another network.</summary>
public static class AddressKind
{
    public const string Evm = "evm", Gem = "gem", Bitcoin = "btc", Tron = "trx", Solana = "sol";
    public static string? Of(string text)
    {
        var a = text.Trim();
        var low = a.ToLowerInvariant();
        if (low.StartsWith("0x")) return Evm;
        if (new[] { Network.Main, Network.Test, Network.Local }.Any(n => low.StartsWith(n.Hrp + "1") || low.StartsWith(n.Hrp + "2"))) return Gem;
        if (low.StartsWith("bc1") || low.StartsWith("tb1") || low.StartsWith("bcrt1")) return Bitcoin;
        if (a.Any(c => !Base58.Letters.Contains(c))) return null;
        return a.Length == 34 && a[0] == 'T' ? Tron : a.Length is >= 32 and <= 44 && Base58.Decode(a)?.Length == 32 ? Solana : a.Length is >= 26 and <= 35 && "13mn2".Contains(a[0]) ? Bitcoin : null;
    }

    public static string Name(string kind) => kind switch { Evm => "an Ethereum type", Gem => "a Bitgem", Bitcoin => "a Bitcoin", Tron => "a Tron", _ => "a Solana" };
}

/// <summary>An EIP-1559 transaction (type 2).</summary>
public sealed record EvmTransaction(long ChainId, ulong Nonce, BigInteger Tip, BigInteger MaxFeePerGas, ulong Gas, string To, BigInteger Value, byte[] Data)
{
    private List<byte[]> Fields() => [Rlp.Number(ChainId), Rlp.Number(Nonce), Rlp.Number(Tip), Rlp.Number(MaxFeePerGas), Rlp.Number(Gas), Rlp.Bytes(To.Length == 0 ? [] : Convert.FromHexString(To[2..])), Rlp.Number(Value), Rlp.Bytes(Data), Rlp.List([])];

    public byte[] SigningHash() => Secp256k1.Keccak([2, .. Rlp.List(Fields())]);

    public byte[] Sign(ReadOnlySpan<byte> secret)
    {
        var sig = Secp256k1.Sign(secret, SigningHash());
        return [2, .. Rlp.List([.. Fields(), Rlp.Number(sig[64]), Rlp.Number(new BigInteger(sig.AsSpan(0, 32), true, true)), Rlp.Number(new BigInteger(sig.AsSpan(32, 32), true, true))])];
    }

    /// <summary>transfer(address,uint256) of a token.</summary>
    public static byte[] Transfer(string to, BigInteger value) => [0xa9, 0x05, 0x9c, 0xbb, .. Word(new BigInteger(Convert.FromHexString(to[2..]), true, true)), .. Word(value)];

    /// <summary>A number as 32 bytes.</summary>
    public static byte[] Word(BigInteger v)
    {
        var b = v.ToByteArray(true, true);
        if (b.Length > 32) throw new WalletException("The amount is too large.");
        return [.. new byte[32 - b.Length], .. b];
    }
}

/// <summary>The way Ethereum writes lists and numbers.</summary>
public static class Rlp
{
    public static byte[] Number(BigInteger v) => Bytes(v.IsZero ? [] : v.ToByteArray(true, true));
    public static byte[] Bytes(byte[] b) => b.Length == 1 && b[0] < 0x80 ? b : [.. Head(0x80, b.Length), .. b];
    public static byte[] List(IEnumerable<byte[]> items) { var all = items.SelectMany(i => i).ToArray(); return [.. Head(0xc0, all.Length), .. all]; }

    private static byte[] Head(int kind, int length)
    {
        if (length < 56) return [(byte)(kind + length)];
        var n = new BigInteger(length).ToByteArray(true, true);
        return [(byte)(kind + 55 + n.Length), .. n];
    }
}
