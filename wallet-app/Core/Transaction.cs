// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Bitgem.Wallet;

/// <summary>An output of an ML-DSA key to spend, or with <paramref name="Lock"/> a ticket or bond: an output of witness
/// version 3 to that script, which <paramref name="KeyHash"/>'s key signs (docs/FINALITY.md 11).</summary>
public sealed record TxInput(string TxId, uint Vout, long Value, byte[] KeyHash, byte[]? Lock = null);
/// <summary>An output to an ML-DSA key, or with <paramref name="Account"/> (20 bytes) a contract call output (OP_4),
/// or with <paramref name="Raw"/> any output script, such as a ticket and its record (docs/FINALITY.md 11).</summary>
public sealed record TxOutput(long Value, byte[] KeyHash, byte[]? Account = null, byte[]? Raw = null);

/// <summary>A payment from ML-DSA outputs to ML-DSA outputs. With <paramref name="call"/> the first
/// input carries a contract call (docs/CONTRACTS.md 3.4), which its signature covers.
/// <paramref name="lockTime"/> is a block height; a ticket can only be spent with one at or past its end.</summary>
public sealed class Transaction(IReadOnlyList<TxInput> inputs, IReadOnlyList<TxOutput> outputs, byte[]? call = null, uint lockTime = 0)
{
    // The signature message is the one of BIP 341 with its own tag, see src/script/interpreter.cpp.
    private static readonly byte[] TagHash = SHA256.HashData("Bitgem/MLDSASighash"u8);
    private const uint Version = 2, Sequence = 0xfffffffd;
    private uint LockTime => lockTime;

    public byte[] SignatureHash(int input)
    {
        var w = new Writer();
        w.Bytes(TagHash).Bytes(TagHash);
        w.Byte(0).Byte(0).U32(Version).U32(LockTime); // epoch, SIGHASH_DEFAULT
        w.Bytes(Hash(s => { foreach (var i in inputs) OutPoint(s, i); }));
        w.Bytes(Hash(s => { foreach (var i in inputs) s.U64((ulong)i.Value); }));
        w.Bytes(Hash(s => { foreach (var i in inputs) Script(s, Spent(i)); }));
        w.Bytes(Hash(s => { foreach (var _ in inputs) s.U32(Sequence); }));
        w.Bytes(Hash(s => { foreach (var o in outputs) s.U64((ulong)o.Value).Do(x => Script(x, o)); }));
        if (call is not null && input == 0)
        {
            // The call is signed as an annex: its SHA-256, with its length in front.
            w.Byte(1).U32(0);
            w.Bytes(SHA256.HashData(new Writer().Compact((ulong)call.Length).Bytes(call).ToArray()));
        }
        else if (inputs[input].Lock is { } lk)
        {
            // A script spend: the "leaf" is the SHA256 of the script, key version 0, no code separator.
            w.Byte(2).U32((uint)input);
            w.Bytes(SHA256.HashData(lk)).Byte(0).U32(0xffffffff);
        }
        else w.Byte(0).U32((uint)input); // key path, no annex
        return SHA256.HashData(w.ToArray());
    }

    /// <summary>The signed transaction. <paramref name="seedOf"/> gives the key seed of an input and the seed is wiped after use.</summary>
    public byte[] Sign(Func<TxInput, byte[]> seedOf)
    {
        var w = new Writer();
        w.U32(Version).Byte(0).Byte(1).Compact((ulong)inputs.Count);
        foreach (var i in inputs) { OutPoint(w, i); w.Byte(0).U32(Sequence); }
        w.Compact((ulong)outputs.Count);
        foreach (var o in outputs) { w.U64((ulong)o.Value); Script(w, o); }
        for (int n = 0; n < inputs.Count; n++)
        {
            var seed = seedOf(inputs[n]);
            try
            {
                var (sig, pub) = Mldsa.Sign(seed, SignatureHash(n));
                if (!SHA256.HashData(pub).AsSpan().SequenceEqual(inputs[n].KeyHash)) throw new CryptographicException("Wrong key for an input");
                var lk = inputs[n].Lock;
                w.Compact(call is not null && n == 0 || lk is not null ? 3UL : 2).Compact((ulong)sig.Length).Bytes(sig).Compact((ulong)pub.Length).Bytes(pub);
                if (lk is not null) w.Compact((ulong)lk.Length).Bytes(lk);
                else if (call is not null && n == 0) w.Compact((ulong)call.Length).Bytes(call);
            }
            finally { CryptographicOperations.ZeroMemory(seed); }
        }
        return w.U32(LockTime).ToArray();
    }

    /// <summary>Size used for fees, rounded up: the witness counts at a quarter.</summary>
    public static long VirtualSize(int inputs, int outputs)
    {
        long basis = 4 + 1 + 41L * inputs + 1 + 43L * outputs + 4;
        long witness = 2 + (1 + 3 + Mldsa.SignatureSize + 3 + Mldsa.PublicKeySize) * (long)inputs;
        return (basis * 4 + witness + 3) / 4;
    }

    /// <summary>Size of a transaction with a call: one call output among the outputs, and the call item.</summary>
    public static long VirtualSize(int inputs, int outputs, int callLength)
    {
        long basis = 4 + 1 + 41L * inputs + 1 + 43L * (outputs - 1) + 31 + 4;
        long item = callLength + (callLength < 253 ? 1 : 3);
        long witness = 2 + (1 + 3 + Mldsa.SignatureSize + 3 + Mldsa.PublicKeySize) * (long)inputs + item;
        return (basis * 4 + witness + 3) / 4;
    }

    /// <summary>The call item of the first input: gas limit, gas price, value, input bytes.</summary>
    public static byte[] CallItem(long gasLimit, long gasPrice, long value, byte[] input) =>
        new Writer().U64((ulong)gasLimit).U64((ulong)gasPrice).U64((ulong)value).Compact((ulong)input.Length).Bytes(input).ToArray();

    private static void OutPoint(Writer w, TxInput i)
    {
        var id = Convert.FromHexString(i.TxId);
        Array.Reverse(id);
        w.Bytes(id).U32(i.Vout);
    }

    /// <summary>The output script an input spends.</summary>
    private static TxOutput Spent(TxInput i) => i.Lock is { } lk
        ? new TxOutput(0, i.KeyHash, Raw: [0x53, 32, .. SHA256.HashData(lk)])
        : new TxOutput(0, i.KeyHash);

    private static void Script(Writer w, TxOutput o)
    {
        if (o.Raw is { } r) w.Compact((ulong)r.Length).Bytes(r);
        else if (o.Account is { } a) w.Byte(22).Byte(0x54).Byte(20).Bytes(a);
        else w.Byte(34).Byte(0x52).Byte(32).Bytes(o.KeyHash);
    }
    private static byte[] Hash(Action<Writer> write) { var w = new Writer(); write(w); return SHA256.HashData(w.ToArray()); }

    internal sealed class Writer
    {
        private readonly MemoryStream _s = new();
        public Writer Byte(byte b) { _s.WriteByte(b); return this; }
        public Writer Bytes(byte[] b) { _s.Write(b); return this; }
        public Writer U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); _s.Write(b); return this; }
        public Writer U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); _s.Write(b); return this; }
        public Writer U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); _s.Write(b); return this; }
        public Writer Compact(ulong v) => v < 253 ? Byte((byte)v) : v <= 0xffff ? Byte(253).U16((ushort)v) : throw new ArgumentOutOfRangeException(nameof(v));
        public Writer Do(Action<Writer> a) { a(this); return this; }
        public byte[] ToArray() => _s.ToArray();
    }
}
