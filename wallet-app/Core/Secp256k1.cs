// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Bitgem.Wallet;

/// <summary>Keys and signatures of Bitcoin and Ethereum type networks, from bitgem-keys.dll. They are not quantum-resistant.</summary>
public static partial class Secp256k1
{
    [LibraryImport("bitgem-keys")] private static partial void bitgem_keccak256(ReadOnlySpan<byte> data, nuint size, Span<byte> hash);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_secp_public(ReadOnlySpan<byte> secret, Span<byte> pub);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_secp_add(Span<byte> secret, ReadOnlySpan<byte> tweak);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_secp_sign(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> hash, Span<byte> sig);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_secp_recover(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> hash, Span<byte> pub);

    [LibraryImport("bitgem-keys")] private static partial void bitgem_ripemd160(ReadOnlySpan<byte> data, nuint size, Span<byte> hash);

    /// <summary>For Bitcoin addresses. .NET does not have it any more.</summary>
    public static byte[] Ripemd160(ReadOnlySpan<byte> data)
    {
        var hash = new byte[20];
        bitgem_ripemd160(data, (nuint)data.Length, hash);
        return hash;
    }

    public static byte[] Keccak(ReadOnlySpan<byte> data)
    {
        var hash = new byte[32];
        bitgem_keccak256(data, (nuint)data.Length, hash);
        return hash;
    }

    /// <summary>65 bytes: 04, x, y.</summary>
    public static byte[] PublicKey(ReadOnlySpan<byte> secret)
    {
        var pub = new byte[65];
        if (secret.Length != 32 || bitgem_secp_public(secret, pub) != 1) throw new WalletException("This is not a valid private key.");
        return pub;
    }

    /// <summary>r, s and the recovery id. Checks the signature before returning it.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> hash)
    {
        if (secret.Length != 32 || hash.Length != 32) throw new ArgumentException("32 bytes expected");
        var sig = new byte[65];
        if (bitgem_secp_sign(secret, hash, sig) != 1 || !Recover(sig, hash).AsSpan().SequenceEqual(PublicKey(secret))) throw new CryptographicException("Signing failed");
        return sig;
    }

    public static byte[] Recover(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> hash)
    {
        if (sig.Length != 65 || hash.Length != 32) throw new ArgumentException("Wrong size");
        var pub = new byte[65];
        if (bitgem_secp_recover(sig, hash, pub) != 1) throw new CryptographicException("Not a signature");
        return pub;
    }

    /// <summary>BIP 32: the private key at the end of a path. Hardened steps have bit 31 set.</summary>
    public static byte[] Derive(ReadOnlySpan<byte> master, params ReadOnlySpan<uint> path)
    {
        var node = HMACSHA512.HashData("Bitcoin seed"u8, master);
        Span<byte> data = stackalloc byte[37];
        try
        {
            foreach (var step in path)
            {
                var key = node.AsSpan(0, 32);
                if (step >> 31 != 0) { data[0] = 0; key.CopyTo(data[1..]); }
                else
                {
                    var pub = PublicKey(key);
                    data[0] = (byte)(2 | pub[64] & 1);
                    pub.AsSpan(1, 32).CopyTo(data[1..]);
                }
                BinaryPrimitives.WriteUInt32BigEndian(data[33..], step);
                var next = HMACSHA512.HashData(node.AsSpan(32), data);
                // Fails with a chance of 1 in 2^127, and then BIP 32 has no key at this place either.
                if (bitgem_secp_add(key, next.AsSpan(0, 32)) != 1) throw new CryptographicException("No key at this path");
                next.AsSpan(32).CopyTo(node.AsSpan(32));
                CryptographicOperations.ZeroMemory(next);
            }
            return node[..32];
        }
        finally { CryptographicOperations.ZeroMemory(node); CryptographicOperations.ZeroMemory(data); }
    }
}
