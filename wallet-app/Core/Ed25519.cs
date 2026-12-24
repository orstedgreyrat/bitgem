// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Bitgem.Wallet;

/// <summary>Keys and signatures of Solana, from bitgem-keys.dll. They are not quantum-resistant.</summary>
public static partial class Ed25519
{
    [LibraryImport("bitgem-keys")] private static partial void bitgem_ed25519_public(ReadOnlySpan<byte> seed, Span<byte> pub);
    [LibraryImport("bitgem-keys")] private static partial void bitgem_ed25519_sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, nuint size, Span<byte> signature);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_ed25519_verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message, nuint size, ReadOnlySpan<byte> pub);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_ed25519_on_curve(ReadOnlySpan<byte> pub);

    public static byte[] PublicKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32) throw new ArgumentException("32 bytes expected");
        var pub = new byte[32];
        bitgem_ed25519_public(seed, pub);
        return pub;
    }

    /// <summary>64 bytes. Checks the signature before returning it.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message)
    {
        if (seed.Length != 32) throw new ArgumentException("32 bytes expected");
        var sig = new byte[64];
        bitgem_ed25519_sign(seed, message, (nuint)message.Length, sig);
        return Verify(sig, message, PublicKey(seed)) ? sig : throw new CryptographicException("Signing failed");
    }

    public static bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message, ReadOnlySpan<byte> pub) =>
        signature.Length == 64 && pub.Length == 32 && bitgem_ed25519_verify(signature, message, (nuint)message.Length, pub) == 1;

    /// <summary>Whether somebody can have the key of an address. Addresses that belong to a program have none.</summary>
    public static bool IsOnCurve(ReadOnlySpan<byte> pub) => pub.Length == 32 && bitgem_ed25519_on_curve(pub) == 1;

    /// <summary>SLIP-0010: the private key at the end of a path. Every step is a hardened one.</summary>
    public static byte[] Derive(ReadOnlySpan<byte> master, params ReadOnlySpan<uint> path)
    {
        var node = HMACSHA512.HashData("ed25519 seed"u8, master);
        Span<byte> data = stackalloc byte[37];
        try
        {
            foreach (var step in path)
            {
                data[0] = 0;
                node.AsSpan(0, 32).CopyTo(data[1..]);
                BinaryPrimitives.WriteUInt32BigEndian(data[33..], step | 0x80000000);
                var next = HMACSHA512.HashData(node.AsSpan(32), data);
                next.CopyTo(node, 0);
                CryptographicOperations.ZeroMemory(next);
            }
            return node[..32];
        }
        finally { CryptographicOperations.ZeroMemory(node); CryptographicOperations.ZeroMemory(data); }
    }
}
