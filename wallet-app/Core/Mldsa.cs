// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Bitgem.Wallet;

/// <summary>ML-DSA-44 keys and signatures, from bitgem-keys.dll (the same code as the node).</summary>
public static partial class Mldsa
{
    public const int SeedSize = 32, PublicKeySize = 1312, SecretKeySize = 2560, SignatureSize = 2420;

    [LibraryImport("bitgem-keys")] private static partial int bitgem_keypair(ReadOnlySpan<byte> seed, Span<byte> pub, Span<byte> sec);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_sign(Span<byte> sig, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> sec, ReadOnlySpan<byte> random);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_verify(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> pub);

    public static byte[] PublicKey(ReadOnlySpan<byte> seed)
    {
        var sec = new byte[SecretKeySize];
        try { return KeyPair(seed, sec); }
        finally { CryptographicOperations.ZeroMemory(sec); }
    }

    /// <summary>Sign a 32-byte hash. Checks the signature before returning it.</summary>
    public static (byte[] Signature, byte[] PublicKey) Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> hash)
    {
        if (hash.Length != 32) throw new ArgumentException("The hash must be 32 bytes");
        var sec = new byte[SecretKeySize];
        try
        {
            var pub = KeyPair(seed, sec);
            var sig = new byte[SignatureSize];
            Span<byte> random = stackalloc byte[32];
            RandomNumberGenerator.Fill(random);
            if (bitgem_sign(sig, hash, sec, random) != 1 || bitgem_verify(sig, hash, pub) != 1) throw new CryptographicException("Signing failed");
            return (sig, pub);
        }
        finally { CryptographicOperations.ZeroMemory(sec); }
    }

    public static bool Verify(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> pub) =>
        signature.Length == SignatureSize && hash.Length == 32 && pub.Length == PublicKeySize && bitgem_verify(signature, hash, pub) == 1;

    private static byte[] KeyPair(ReadOnlySpan<byte> seed, byte[] sec)
    {
        if (seed.Length != SeedSize) throw new ArgumentException("The seed must be 32 bytes");
        var pub = new byte[PublicKeySize];
        if (bitgem_keypair(seed, pub, sec) != 1) throw new CryptographicException("Key generation failed");
        return pub;
    }
}

/// <summary>SLH-DSA-SHA2-128s (FIPS 205), the second signature of a vault, from bitgem-keys.dll. It rests on SHA-256 only.</summary>
public static partial class Slhdsa
{
    public const int SeedSize = 48, PublicKeySize = 32, SecretKeySize = 64, SignatureSize = 7856;

    [LibraryImport("bitgem-keys")] private static partial int bitgem_slh_keypair(ReadOnlySpan<byte> seed, Span<byte> pub, Span<byte> sec);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_slh_sign(Span<byte> sig, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> sec, ReadOnlySpan<byte> random);
    [LibraryImport("bitgem-keys")] private static partial int bitgem_slh_verify(ReadOnlySpan<byte> sig, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> pub);

    public static byte[] PublicKey(ReadOnlySpan<byte> seed)
    {
        Span<byte> sec = stackalloc byte[SecretKeySize];
        try { return KeyPair(seed, sec); }
        finally { CryptographicOperations.ZeroMemory(sec); }
    }

    /// <summary>Sign a 32-byte hash. Checks the signature before returning it.</summary>
    public static (byte[] Signature, byte[] PublicKey) Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> hash)
    {
        if (hash.Length != 32) throw new ArgumentException("The hash must be 32 bytes");
        Span<byte> sec = stackalloc byte[SecretKeySize];
        try
        {
            var pub = KeyPair(seed, sec);
            var sig = new byte[SignatureSize];
            Span<byte> random = stackalloc byte[16];
            RandomNumberGenerator.Fill(random);
            if (bitgem_slh_sign(sig, hash, sec, random) != 1 || bitgem_slh_verify(sig, hash, pub) != 1) throw new CryptographicException("Signing failed");
            return (sig, pub);
        }
        finally { CryptographicOperations.ZeroMemory(sec); }
    }

    private static byte[] KeyPair(ReadOnlySpan<byte> seed, Span<byte> sec)
    {
        if (seed.Length != SeedSize) throw new ArgumentException("The seed must be 48 bytes");
        var pub = new byte[PublicKeySize];
        if (bitgem_slh_keypair(seed, pub, sec) != 1) throw new CryptographicException("Key generation failed");
        return pub;
    }
}
