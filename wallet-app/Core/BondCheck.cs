// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Text;

namespace Bitgem.Wallet;

/// <summary>Checks the outputs of a bond that a node made, before the wallet signs them. The node may run on a VPS: a node that
/// somebody else has taken over must not get the GEM, the reward or an order that the owner did not give (src/bitgem/finality/chain.cpp).</summary>
public static class BondCheck
{
    private const byte Name = 6, OpenBond = 7, Order = 8, Add = 9;
    private static readonly string[] Orders = ["stoprenewing", "renew", "redeem"];
    private static readonly int[] Days = [30, 180, 365];

    private static WalletException Wrong => new("The node did not make what was asked for, so nothing was signed or sent. If it runs on a VPS, somebody else may control that server.");

    /// <summary>The output of a ticket that is locked until block <paramref name="end"/>, or with 0 of an open bond: only the owner's key,
    /// or both keys of a vault, can spend it.</summary>
    public static byte[] LockOutput((byte[] Hash, bool Vault) owner, int end = 0)
    {
        if (owner.Vault) return [0x56, 0x20, .. SHA256.HashData([.. BitConverter.GetBytes(end), .. owner.Hash])];
        byte[] script = [.. Number(end), 0xb1, 0x75, 0x76, 0xa8, 0x20, .. owner.Hash, 0x88, 0xac];
        return [0x53, 0x20, .. SHA256.HashData(script)];
    }

    /// <summary>A number as a script writes it.</summary>
    private static byte[] Number(int n)
    {
        if (n == 0) return [0x00];
        if (n is > 0 and <= 16) return [(byte)(0x50 + n)];
        var b = new List<byte>();
        for (var v = n; v > 0; v >>= 8) b.Add((byte)v);
        if (b[^1] >= 0x80) b.Add(0);
        return [(byte)b.Count, .. b];
    }

    public static void Lock(byte[] script, (byte[] Hash, bool Vault) owner, int end = 0) { if (!script.AsSpan().SequenceEqual(LockOutput(owner, end))) throw Wrong; }

    /// <summary>The record of a new bond in output 0. The signature after it is checked by the network; without a good one there is no bond, and the GEM stay the owner's.</summary>
    public static void Bond(byte[] script, ValidatorRequest r, (byte[] Hash, bool Vault) owner, (byte[] Hash, bool Vault) reward, byte[] key)
    {
        int commission = r.Commission * 100, period = Array.IndexOf(Days, r.Days);
        if (period < 0) throw Wrong;
        Same(script, [OpenBond, 0, (byte)commission, (byte)(commission >> 8), (byte)(period | (owner.Vault ? 0x80 : 0) | (reward.Vault ? 0x40 : 0)), (byte)(r.Renew ? 1 : 0), .. owner.Hash, .. reward.Hash, .. key], Mldsa.SignatureSize);
    }

    public static void NameOf(byte[] script, string name, byte[] key)
    {
        var record = Read(script);
        byte[] rest = [(byte)name.Length, .. Encoding.ASCII.GetBytes(name), .. key];
        // The count in between only says how often the name has changed.
        if (record.Length != 5 + rest.Length + Mldsa.SignatureSize || record[0] != Name || !record.AsSpan(5, rest.Length).SequenceEqual(rest)) throw Wrong;
    }

    public static void OrderOf(byte[] script, string id, string order)
    {
        int n = Array.IndexOf(Orders, order);
        if (n < 0) throw Wrong;
        Same(script, [Order, .. IdOf(id), (byte)n], 0);
    }

    /// <summary>The record that adds GEM to a bond, with the new bond in output 0.</summary>
    public static void AddTo(byte[] script, string id) => Same(script, [Add, 0, .. IdOf(id)], 0);

    private static byte[] IdOf(string id) { var b = Convert.FromHexString(id); Array.Reverse(b); return b; }

    private static void Same(byte[] script, byte[] begins, int more)
    {
        var record = Read(script);
        if (record.Length != begins.Length + more || !record.AsSpan(0, begins.Length).SequenceEqual(begins)) throw Wrong;
    }

    /// <summary>What an OP_RETURN output carries, after its tag.</summary>
    private static byte[] Read(byte[] s)
    {
        if (s.Length == 0 || s[0] != 0x6a) throw Wrong;
        var all = new List<byte>();
        for (int at = 1; at < s.Length;)
        {
            int size = s[at++];
            if (size == 0x4c && at < s.Length) size = s[at++];
            else if (size == 0x4d && at + 1 < s.Length) { size = s[at] | s[at + 1] << 8; at += 2; }
            else if (size > 75) throw Wrong;
            if (size > s.Length - at) throw Wrong;
            all.AddRange(s.AsSpan(at, size));
            at += size;
        }
        if (all.Count < 5 || !all.Take(4).SequenceEqual("GEMS"u8.ToArray())) throw Wrong;
        return [.. all.Skip(4)];
    }
}
