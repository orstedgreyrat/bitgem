// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Bitgem.Wallet;

/// <param name="Genesis">The number of the first block, which tells networks apart.</param>
/// <param name="Lag">Blocks to stay behind the newest one, because a public server is many computers that are not equally fast.</param>
public sealed record TronNetwork(string Genesis, string Server, string Backup, string TestName, int Lag = 2) : CoinNetwork("trx", "Tron", "TRX", "Tron", 6, Server, Backup, TestName)
{
    public override string Kind => AddressKind.Tron;
    public static readonly TronNetwork Main = new("00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc", "https://tron-rpc.publicnode.com", "https://api.trongrid.io", "");
    public static readonly TronNetwork Nile = new("0000000000000000d698d4192c56cb6be724a558448e2684802de4d6cd8690dc", "https://nile.trongrid.io", "https://nile.trongrid.io", "Nile");
    public static readonly TronNetwork Current = Main;
}

/// <summary>Tron addresses: the same 20 bytes as on Ethereum, written another way.</summary>
public static class TronAddress
{
    public static string FromKey(ReadOnlySpan<byte> secret) => FromPublic(Secp256k1.PublicKey(secret));
    public static string FromPublic(ReadOnlySpan<byte> pub65) => FromBytes([0x41, .. Secp256k1.Keccak(pub65[1..])[12..]]);
    public static string FromBytes(byte[] b21) => BtcAddress.ToBase58(b21);

    /// <summary>The address, or a <see cref="WalletException"/> that says what is wrong.</summary>
    public static string Parse(string text)
    {
        var a = text.Trim();
        if (a.Length == 0) throw new WalletException("Enter an address.");
        if (AddressKind.Of(a) is { } kind and not AddressKind.Tron) throw new WalletException($"This is {AddressKind.Name(kind)} address, not one of Tron.");
        if (a[0] != 'T') throw new WalletException("An address of Tron starts with T.");
        if (a.Length != 34) throw new WalletException($"An address has 34 characters. There are {a.Length} now.");
        var b = BtcAddress.FromBase58(a) ?? throw new WalletException("There is a typing mistake in the address.");
        if (b.Length != 21 || b[0] != 0x41) throw new WalletException("This is not a Tron address.");
        if (b.Skip(1).All(x => x == 0)) throw new WalletException("Nobody owns this address. Coins sent there are lost.");
        return a;
    }

    /// <summary>The 21 bytes of an address that was checked before.</summary>
    public static byte[] Bytes(string address) => BtcAddress.FromBase58(address)!;
    /// <summary>The form that contracts know: 20 bytes in a field of 32.</summary>
    public static byte[] Word(string address) => [.. new byte[12], .. Bytes(address)[1..]];
}

/// <summary>A payment of TRX, or a call of a contract. Written in the protocol buffer format of Tron.</summary>
/// <param name="RefBlock">Names a block that the payment builds on, so that it is not valid on another network or fork.</param>
/// <param name="Expiration">In milliseconds. After this time the network does not take it any more.</param>
/// <param name="FeeLimit">The most that the work of a contract may cost.</param>
public sealed record TronTransaction(byte[] RefBlock, long Expiration, long Timestamp, byte[] From, byte[] To, long Value, byte[] Data, long FeeLimit)
{
    public static byte[] RefOf(string blockId) { var b = Convert.FromHexString(blockId); return [.. b[6..8], .. b[8..16]]; }

    /// <summary>transfer(address,uint256) of a token.</summary>
    public static byte[] Transfer(string to, BigInteger value) => [0xa9, 0x05, 0x9c, 0xbb, .. TronAddress.Word(to), .. EvmTransaction.Word(value)];

    private static byte[] Varint(ulong v)
    {
        var b = new List<byte>();
        for (; v >= 0x80; v >>= 7) b.Add((byte)(v | 0x80));
        b.Add((byte)v);
        return [.. b];
    }
    private static byte[] Number(int field, long v) => v == 0 ? [] : [.. Varint((ulong)field << 3), .. Varint((ulong)v)];
    private static byte[] Bytes(int field, byte[] v) => v.Length == 0 ? [] : [.. Varint((ulong)field << 3 | 2), .. Varint((ulong)v.Length), .. v];

    public byte[] RawData()
    {
        var call = Data.Length > 0;
        byte[] contract = [.. Bytes(1, From), .. Bytes(2, To), .. Number(3, Value), .. Bytes(4, Data)];
        byte[] any = [.. Bytes(1, Encoding.ASCII.GetBytes($"type.googleapis.com/protocol.{(call ? "TriggerSmartContract" : "TransferContract")}")), .. Bytes(2, contract)];
        return [.. Bytes(1, RefBlock[..2]), .. Bytes(4, RefBlock[2..]), .. Number(8, Expiration), .. Bytes(11, [.. Number(1, call ? 31 : 1), .. Bytes(2, any)]), .. Number(14, Timestamp), .. Number(18, FeeLimit)];
    }

    public byte[] Hash() => SHA256.HashData(RawData());

    public byte[] Sign(ReadOnlySpan<byte> secret)
    {
        var raw = RawData();
        var sig = Secp256k1.Sign(secret, SHA256.HashData(raw));
        sig[64] += 27;
        return [.. Bytes(1, raw), .. Bytes(2, sig)];
    }

    /// <summary>What the network counts as its size: the payment, its signature (67 bytes) and 64 bytes for the result.</summary>
    public int Bandwidth() => Bytes(1, RawData()).Length + 67 + 64;
}
