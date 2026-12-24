// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Numerics;
using System.Security.Cryptography;

namespace Bitgem.Wallet;

/// <summary>What differs between the real Bitcoin network and its test networks.</summary>
/// <param name="CoinType">The number in the path of the keys: 0 for real coins, 1 for all test networks.</param>
/// <param name="Server">A server with the Esplora interface.</param>
/// <param name="Backup">Another one, for when the first cannot be reached. Some internet providers block one of them.</param>
public sealed record BtcNetwork(string Hrp, uint CoinType, byte KeyHash, byte ScriptHash, byte Wif, string Genesis, string Server, string Backup, string TestName)
{
    public const string Id = "btc", Name = "Bitcoin";
    public static readonly BtcNetwork Main = new("bc", 0, 0x00, 0x05, 0x80, "000000000019d6689c085ae165831e934ff763ae46a2a6c172b3f1b60a8ce26f", "https://blockstream.info/api", "https://mempool.space/api", "");
    public static readonly BtcNetwork Signet = new("tb", 1, 0x6f, 0xc4, 0xef, "00000008819873e925422c1ff0f99f7cc9bbb232af63a077a480a3633bee1ef6", "https://blockstream.info/signet/api", "https://mempool.space/signet/api", "Signet");
    public static readonly BtcNetwork Current = Main;
}

/// <summary>Bitcoin addresses. The wallet itself uses P2WPKH (BIP 84); payments can go to every usual kind.</summary>
public static class BtcAddress
{
    public static byte[] Hash160(ReadOnlySpan<byte> data) => Secp256k1.Ripemd160(SHA256.HashData(data));
    public static byte[] Compressed(ReadOnlySpan<byte> pub65) => [(byte)(2 | pub65[64] & 1), .. pub65[1..33]];

    public static string FromKey(ReadOnlySpan<byte> secret, BtcNetwork net) => Bech32m.EncodeSegwit(net.Hrp, 0, Hash160(Compressed(Secp256k1.PublicKey(secret))));

    /// <summary>The address as it is usually written, and the script that pays to it. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public static (string Address, byte[] Script) Parse(string text, BtcNetwork net)
    {
        var a = text.Trim();
        if (a.Length == 0) throw new WalletException("Enter an address.");
        if (AddressKind.Of(a) is { } kind and not AddressKind.Bitcoin) throw new WalletException($"This is {AddressKind.Name(kind)} address, not one of Bitcoin.");
        var low = a.ToLowerInvariant();
        if (new[] { "bc1", "tb1", "bcrt1" }.FirstOrDefault(low.StartsWith) is { } start)
        {
            if (start != net.Hrp + "1") throw OtherNetwork(net);
            var (version, program) = Bech32m.DecodeSegwit(a, net.Hrp);
            if (!(version == 0 && program.Length is 20 or 32 || version == 1 && program.Length == 32)) throw new WalletException("This kind of address is not supported.");
            return (low, [(byte)(version == 0 ? 0 : 0x50 + version), (byte)program.Length, .. program]);
        }
        var data = FromBase58(a) ?? throw new WalletException("There is a typing mistake in the address.");
        if (data.Length != 21) throw new WalletException("This is not a Bitcoin address.");
        if (data[0] == net.KeyHash) return (a, [0x76, 0xa9, 20, .. data[1..], 0x88, 0xac]);
        if (data[0] == net.ScriptHash) return (a, [0xa9, 20, .. data[1..], 0x87]);
        throw new[] { BtcNetwork.Main, BtcNetwork.Signet }.Any(n => data[0] == n.KeyHash || data[0] == n.ScriptHash) ? OtherNetwork(net) : new WalletException("This is not a Bitcoin address.");
    }

    private static WalletException OtherNetwork(BtcNetwork net) => new(net.TestName.Length > 0
        ? $"This address is of the real Bitcoin network. The wallet uses the test network {net.TestName}, where addresses start with {net.Hrp}1."
        : "This address belongs to a test network of Bitcoin.");

    /// <summary>The bytes without the four that check them, or null when they do not fit.</summary>
    public static byte[]? FromBase58(string text)
    {
        var all = Base58.Decode(text);
        if (all is null || all.Length < 5) return null;
        var data = all[..^4];
        return SHA256.HashData(SHA256.HashData(data)).AsSpan(0, 4).SequenceEqual(all.AsSpan(data.Length)) ? data : null;
    }

    public static string ToBase58(byte[] data) => Base58.Encode([.. data, .. SHA256.HashData(SHA256.HashData(data))[..4]]);
}

/// <summary>Bytes as letters and digits without those that look alike.</summary>
public static class Base58
{
    public const string Letters = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    public static byte[]? Decode(string text)
    {
        BigInteger v = 0;
        foreach (var c in text)
        {
            var d = Letters.IndexOf(c);
            if (d < 0) return null;
            v = v * 58 + d;
        }
        return [.. new byte[text.TakeWhile(c => c == '1').Count()], .. v.IsZero ? [] : v.ToByteArray(true, true)];
    }

    public static string Encode(byte[] data)
    {
        var v = new BigInteger(data, true, true);
        var s = "";
        for (; !v.IsZero; v /= 58) s = Letters[(int)(v % 58)] + s;
        return new string('1', data.TakeWhile(b => b == 0).Count()) + s;
    }
}

/// <summary>Bitcoin private keys as other wallets write them (WIF).</summary>
public static class BtcPrivateKey
{
    public static string Format(ReadOnlySpan<byte> key, BtcNetwork net) => BtcAddress.ToBase58([net.Wif, .. key, 1]);

    public static byte[] Parse(string text, BtcNetwork net)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (text.Length == 64 && text.All(char.IsAsciiHexDigit)) return Convert.FromHexString(text);
        if (text.Length is not (51 or 52)) throw new WalletException($"A Bitcoin private key has 52 characters. There are {text.Length} now.");
        var data = BtcAddress.FromBase58(text) ?? throw new WalletException("There is a typing mistake in the key.");
        if (data[0] != net.Wif) throw new WalletException(data[0] == BtcNetwork.Main.Wif ? $"This key is of the real Bitcoin network. The wallet uses the test network {net.TestName} for now." : "This is not a key of this Bitcoin network.");
        if (data.Length == 33) throw new WalletException("This is a very old kind of key. Its coins are on an address that this wallet cannot use.");
        if (data.Length != 34 || data[33] != 1) throw new WalletException("This is not a Bitcoin private key.");
        return data[1..33];
    }
}

/// <summary>A coin of this wallet: an output of a transaction.</summary>
public sealed record BtcCoin(string TxId, uint Vout, long Value, string Address);
public sealed record BtcOutput(long Value, byte[] Script);

/// <summary>A payment from P2WPKH coins (BIP 141, 143).</summary>
/// <param name="sequences">Only given to check transactions of others. The wallet always uses the usual numbers.</param>
public sealed class BtcTransaction(IReadOnlyList<BtcCoin> inputs, IReadOnlyList<BtcOutput> outputs, uint version = 2, uint lockTime = 0, IReadOnlyList<uint>? sequences = null)
{
    private uint Sequence(int n) => sequences?[n] ?? 0xfffffffd;
    private static byte[] Twice(byte[] b) => SHA256.HashData(SHA256.HashData(b));

    private static void Point(Transaction.Writer w, BtcCoin c)
    {
        var id = Convert.FromHexString(c.TxId);
        Array.Reverse(id);
        w.Bytes(id).U32(c.Vout);
    }

    private void Outputs(Transaction.Writer w)
    {
        foreach (var o in outputs) w.U64((ulong)o.Value).Compact((ulong)o.Script.Length).Bytes(o.Script);
    }

    private static byte[] Hash(Action<Transaction.Writer> write) { var w = new Transaction.Writer(); write(w); return Twice(w.ToArray()); }

    /// <summary>What the signature of an input signs. It covers the value, so a server that lies about it cannot raise the fee.</summary>
    public byte[] SignatureHash(int n, byte[] keyHash) => Hash(w =>
    {
        w.U32(version);
        w.Bytes(Hash(x => { foreach (var i in inputs) Point(x, i); }));
        w.Bytes(Hash(x => { for (int i = 0; i < inputs.Count; i++) x.U32(Sequence(i)); }));
        Point(w, inputs[n]);
        w.Bytes([0x19, 0x76, 0xa9, 20, .. keyHash, 0x88, 0xac]).U64((ulong)inputs[n].Value).U32(Sequence(n));
        w.Bytes(Hash(Outputs)).U32(lockTime).U32(1); // SIGHASH_ALL
    });

    /// <summary>The number that names this transaction. The signatures are not part of it.</summary>
    public string TxId()
    {
        var id = Hash(w =>
        {
            w.U32(version);
            Body(w);
            w.U32(lockTime);
        });
        Array.Reverse(id);
        return Convert.ToHexStringLower(id);
    }

    private void Body(Transaction.Writer w)
    {
        w.Compact((ulong)inputs.Count);
        for (int i = 0; i < inputs.Count; i++) { Point(w, inputs[i]); w.Byte(0).U32(Sequence(i)); }
        w.Compact((ulong)outputs.Count);
        Outputs(w);
    }

    /// <summary>The signed transaction. The keys are wiped after use.</summary>
    public byte[] Sign(Func<BtcCoin, byte[]> keyOf, BtcNetwork net)
    {
        var w = new Transaction.Writer();
        w.U32(version).Byte(0).Byte(1);
        Body(w);
        for (int n = 0; n < inputs.Count; n++)
        {
            var key = keyOf(inputs[n]);
            try
            {
                if (BtcAddress.FromKey(key, net) != inputs[n].Address) throw new CryptographicException("Wrong key for an input");
                var pub = BtcAddress.Compressed(Secp256k1.PublicKey(key));
                byte[] sig = [.. Der(Secp256k1.Sign(key, SignatureHash(n, BtcAddress.Hash160(pub)))), 1];
                w.Byte(2).Byte((byte)sig.Length).Bytes(sig).Byte((byte)pub.Length).Bytes(pub);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        return w.U32(lockTime).ToArray();
    }

    /// <summary>r and s in the form that Bitcoin wants.</summary>
    public static byte[] Der(ReadOnlySpan<byte> sig65)
    {
        static byte[] Number(ReadOnlySpan<byte> b)
        {
            b = b.TrimStart((byte)0);
            byte[] v = b[0] >= 0x80 ? [0, .. b] : [.. b];
            return [2, (byte)v.Length, .. v];
        }
        byte[] both = [.. Number(sig65[..32]), .. Number(sig65[32..64])];
        return [0x30, (byte)both.Length, .. both];
    }

    /// <summary>Size used for fees, rounded up: the signatures count at a quarter.</summary>
    public static long VirtualSize(int inputs, IEnumerable<int> scripts)
    {
        var list = scripts.ToList();
        long basis = 4 + (inputs < 253 ? 1 : 3) + 41L * inputs + 1 + list.Sum(s => 9L + s) + 4;
        return (basis * 4 + 2 + 108L * inputs + 3) / 4;
    }
}
