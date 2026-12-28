// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Bitgem.Wallet;

/// <summary>The recovery words: BIP 39, English. 24 words hold 256 bits, 12 words hold 128 bits.</summary>
public static class RecoveryWords
{
    public static readonly string[] List = LoadList();

    private static string[] LoadList()
    {
        using var s = typeof(RecoveryWords).Assembly.GetManifestResourceStream("english.txt")!;
        return new StreamReader(s).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static string[] FromEntropy(ReadOnlySpan<byte> entropy)
    {
        if (entropy.Length is not (16 or 32)) throw new ArgumentException("128 or 256 bits expected");
        Span<byte> bits = stackalloc byte[entropy.Length + 1];
        entropy.CopyTo(bits);
        bits[^1] = SHA256.HashData(entropy)[0]; // 12 words only take the first 4 bits of this
        var words = new string[entropy.Length * 3 / 4];
        for (int i = 0; i < words.Length; i++)
        {
            int v = 0;
            for (int b = i * 11; b < i * 11 + 11; b++) v = v << 1 | bits[b / 8] >> (7 - b % 8) & 1;
            words[i] = List[v];
        }
        CryptographicOperations.ZeroMemory(bits);
        return words;
    }

    /// <summary>Read words typed by a person. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public static byte[] ToEntropy(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is not (12 or 24)) throw new WalletException($"Enter all 12 or 24 words. There are {words.Length} now.");
        var bits = new byte[words.Length * 4 / 3 + 1];
        for (int i = 0; i < words.Length; i++)
        {
            int v = Array.BinarySearch(List, words[i], StringComparer.Ordinal);
            if (v < 0) throw new WalletException($"Word {i + 1}, \"{words[i]}\", is not in the word list. Check the spelling.");
            for (int k = 0; k < 11; k++) if ((v >> (10 - k) & 1) != 0) bits[(i * 11 + k) / 8] |= (byte)(128 >> (i * 11 + k) % 8);
        }
        var entropy = bits[..^1];
        var check = SHA256.HashData(entropy)[0] & (words.Length == 12 ? 0xf0 : 0xff);
        if (check != bits[^1]) throw new WalletException("These words do not belong together. Check each word and the order.");
        return entropy;
    }
}

/// <summary>The private key of one address: the 32-byte ML-DSA-44 seed, written as 64 hexadecimal characters.</summary>
public static class PrivateKey
{
    public static string Format(ReadOnlySpan<byte> seed) => Convert.ToHexStringLower(seed);

    /// <summary>Read a key typed or pasted by a person. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public static byte[] Parse(string text)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..]; // the usual way to write keys of Ethereum type networks
        if (text.Length is 51 or 52 && text[0] is '5' or 'K' or 'L' or 'c' or '9') throw new WalletException("This looks like a Bitcoin private key. Choose Bitcoin as its network.");
        if (text.FirstOrDefault(c => !char.IsAsciiHexDigit(c)) is var bad and not '\0') throw new WalletException($"\"{bad}\" cannot be in a private key. It only has the characters 0-9 and a-f.");
        if (text.Length != 64) throw new WalletException($"A private key has 64 characters. There are {text.Length} now.");
        return Convert.FromHexString(text);
    }
}

/// <summary>
/// All keys of one wallet, from its recovery words:
///   master = PBKDF2-HMAC-SHA512(words, "mnemonic", 2048 rounds), as in BIP 39
///   seed   = first 32 bytes of HMAC-SHA512(master, "Bitgem/ML-DSA-44/v1" || account || chain || index)
/// with 32-bit big-endian numbers. Chain 0 receives payments, chain 1 takes change.
/// A wallet made from a private key has that one key only, as number 0 of chain 0.
/// A vault (gem2z...) has two keys that nothing else uses:
///   ML-DSA-44 seed = first 32 bytes of HMAC-SHA512(master, "Bitgem/vault/ML-DSA-44/v1" || account || chain || index)
///   SLH-DSA seed   = first 48 bytes of HMAC-SHA512(master, "Bitgem/vault/SLH-DSA-SHA2-128s/v1" || account || chain || index)
/// A wallet made from a private key has no vault.
///
/// Ethereum type networks use the same master in the standard way, BIP 32 with the path
/// m/44'/60'/0'/0/0, so the same words give the same address in other wallets.
/// Bitcoin does the same with BIP 84: m/84'/0'/0'/chain/index.
/// A validator (docs/FINALITY.md) has two more keys, for wallets of both kinds:
///   seed   = first 32 bytes of HMAC-SHA512(master, "Bitgem/validator/v1" || role || number)
/// Role 0 signs the checkpoints, role 1 pays the small fees. The number is 0 unless a key lost its right to sign.
/// Tron: m/44'/195'/0'/0/0. Solana, with Ed25519 keys and SLIP-0010: m/44'/501'/0'/0'.
/// </summary>
public sealed class KeyTree : IDisposable
{
    private static readonly byte[] Tag = "Bitgem/ML-DSA-44/v1"u8.ToArray();
    private static readonly byte[] ValidatorTag = "Bitgem/validator/v1"u8.ToArray();
    private static readonly byte[] VaultTag = "Bitgem/vault/ML-DSA-44/v1"u8.ToArray(), VaultSlhTag = "Bitgem/vault/SLH-DSA-SHA2-128s/v1"u8.ToArray();
    private readonly byte[] _master;
    private readonly bool _single;

    public KeyTree(ReadOnlySpan<byte> secret, bool singleKey = false)
    {
        _single = singleKey;
        if (singleKey)
        {
            if (secret.Length != Mldsa.SeedSize) throw new ArgumentException("A private key has 32 bytes");
            _master = secret.ToArray();
            return;
        }
        var phrase = Encoding.UTF8.GetBytes(string.Join(' ', RecoveryWords.FromEntropy(secret)));
        _master = Rfc2898DeriveBytes.Pbkdf2(phrase, "mnemonic"u8, 2048, HashAlgorithmName.SHA512, 64);
        CryptographicOperations.ZeroMemory(phrase);
    }

    public byte[] Seed(uint chain, uint index, uint account = 0)
    {
        if (_single) return chain == 0 && index == 0 && account == 0 ? [.. _master] : throw new ArgumentOutOfRangeException(nameof(index), "This wallet has one key");
        return Part(Tag, 32, account, chain, index);
    }

    private byte[] Part(byte[] tag, int size, params ReadOnlySpan<uint> numbers)
    {
        var msg = new byte[tag.Length + 4 * numbers.Length];
        tag.CopyTo(msg, 0);
        for (int i = 0; i < numbers.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(tag.Length + 4 * i), numbers[i]);
        var full = HMACSHA512.HashData(_master, msg);
        var seed = full[..size];
        CryptographicOperations.ZeroMemory(full);
        return seed;
    }

    /// <summary>The secret of a vault: the ML-DSA-44 seed and the SLH-DSA seed, one after the other.</summary>
    public byte[] VaultSeed(uint index, uint chain = 0, uint account = 0)
    {
        if (_single) throw new InvalidOperationException("A wallet made from a private key has no vault");
        byte[] first = Part(VaultTag, Mldsa.SeedSize, account, chain, index), second = Part(VaultSlhTag, Slhdsa.SeedSize, account, chain, index);
        byte[] both = [.. first, .. second];
        CryptographicOperations.ZeroMemory(first);
        CryptographicOperations.ZeroMemory(second);
        return both;
    }

    public string VaultAddress(uint index, Network net)
    {
        var seed = VaultSeed(index);
        try { return Bech32m.EncodeVault(net.Hrp, SHA256.HashData([.. Mldsa.PublicKey(seed.AsSpan(0, Mldsa.SeedSize)), .. Slhdsa.PublicKey(seed.AsSpan(Mldsa.SeedSize))])); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>A key of the wallet's validator. It opens none of the wallet's addresses, so the Miner may have it.</summary>
    public byte[] ValidatorSeed(uint role, uint number)
    {
        var msg = new byte[ValidatorTag.Length + 8];
        ValidatorTag.CopyTo(msg, 0);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(ValidatorTag.Length), role);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(ValidatorTag.Length + 4), number);
        var full = HMACSHA512.HashData(_master, msg);
        var seed = full[..32];
        CryptographicOperations.ZeroMemory(full);
        return seed;
    }

    /// <summary>The key of the one address that all Ethereum type networks share.</summary>
    public byte[] EvmKey() => _single ? [.. _master] : Secp256k1.Derive(_master, 0x8000002c, 0x8000003c, 0x80000000, 0, 0);

    /// <summary>The key of the one address that a wallet has on the networks of a kind, see <see cref="AddressKind"/>.</summary>
    public byte[] AccountKey(string kind) => kind switch
    {
        AddressKind.Evm => EvmKey(),
        AddressKind.Tron => _single ? [.. _master] : Secp256k1.Derive(_master, 0x8000002c, 0x800000c3, 0x80000000, 0, 0),
        AddressKind.Solana => _single ? [.. _master] : Ed25519.Derive(_master, 44, 501, 0, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The key of a Bitcoin address, BIP 84.</summary>
    public byte[] BtcKey(uint chain, uint index, BtcNetwork net) => _single ? [.. _master] : Secp256k1.Derive(_master, 0x80000054, 0x80000000 + net.CoinType, 0x80000000, chain, index);

    public string Address(uint chain, uint index, Network net)
    {
        var seed = Seed(chain, index);
        try { return Bech32m.Encode(net.Hrp, SHA256.HashData(Mldsa.PublicKey(seed))); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_master);
}

/// <summary>An error with a message that can be shown to the user.</summary>
public class WalletException(string message) : Exception(message);
