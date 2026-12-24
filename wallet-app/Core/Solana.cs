// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <param name="Genesis">The hash of the first block, which tells networks apart.</param>
public sealed record SolNetwork(string Genesis, string Server, string Backup, string TestName) : CoinNetwork("sol", "Solana", "SOL", "Solana", 9, Server, Backup, TestName)
{
    public override string Kind => AddressKind.Solana;
    public static readonly SolNetwork Main = new("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d", "https://solana-rpc.publicnode.com", "https://api.mainnet-beta.solana.com", "");
    public static readonly SolNetwork Devnet = new("EtWTRABZaYq6iMfeYKouRu166VU2xqa1wcaWoxPkrZBG", "https://api.devnet.solana.com", "https://api.devnet.solana.com", "Devnet");
    public static readonly SolNetwork Current = Main;
}

/// <summary>Solana addresses: a public key, or the place of a program or of its data.</summary>
public static class SolAddress
{
    public static readonly byte[] SystemProgram = new byte[32];
    public static readonly byte[] TokenProgram = Base58.Decode("TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA")!;
    /// <summary>Where a payment says how much work it may take and what it pays for its turn.</summary>
    public static readonly byte[] Budget = Base58.Decode("ComputeBudget111111111111111111111111111111")!;
    public static readonly byte[] TokenAccounts = Base58.Decode("ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL")!;

    public static string FromKey(ReadOnlySpan<byte> seed) => Base58.Encode(Ed25519.PublicKey(seed));

    /// <summary>The address, or a <see cref="WalletException"/> that says what is wrong. Solana addresses have no check on typing mistakes. About half of them are found because nobody can own the result.</summary>
    public static string Parse(string text)
    {
        var a = text.Trim();
        if (a.Length == 0) throw new WalletException("Enter an address.");
        if (AddressKind.Of(a) is { } kind and not AddressKind.Solana) throw new WalletException($"This is {AddressKind.Name(kind)} address, not one of Solana.");
        var b = Base58.Decode(a) ?? throw new WalletException("There is a character in the address that cannot be there.");
        if (b.Length != 32) throw new WalletException("This is not a Solana address. It is too long or too short.");
        if (!Ed25519.IsOnCurve(b) || b.All(x => x == 0)) throw new WalletException("No person can own this address. It has a typing mistake, or it belongs to a program.");
        return a;
    }

    public static byte[] Bytes(string address) => Base58.Decode(address)!;

    /// <summary>The account that holds one token of one owner.</summary>
    public static byte[] TokenAccount(byte[] owner, byte[] mint)
    {
        for (int bump = 255; bump >= 0; bump--)
        {
            var a = SHA256.HashData([.. owner, .. TokenProgram, .. mint, (byte)bump, .. TokenAccounts, .. "ProgramDerivedAddress"u8]);
            if (!Ed25519.IsOnCurve(a)) return a;
        }
        throw new CryptographicException("No address"); // has a chance of 1 in 2^256
    }
}

/// <summary>Solana private keys as other wallets write them: the key and its address, 64 bytes together.</summary>
public static class SolPrivateKey
{
    public static string Format(ReadOnlySpan<byte> seed) => Base58.Encode([.. seed, .. Ed25519.PublicKey(seed)]);

    /// <summary>Read a key typed or pasted by a person: the usual form, or the list of numbers in the files of the Solana tools.</summary>
    public static byte[] Parse(string text)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        byte[] all;
        if (text.StartsWith('['))
        {
            try { all = [.. JsonSerializer.Deserialize<int[]>(text)!.Select(n => checked((byte)n))]; }
            catch (Exception e) when (e is JsonException or OverflowException) { throw new WalletException("This list of numbers is not complete."); }
        }
        else
        {
            if (text.Length == 64 && text.All(char.IsAsciiHexDigit)) throw new WalletException("This looks like a key of Bitgem, Tron or an Ethereum type network. Choose the right network.");
            all = Base58.Decode(text) ?? throw new WalletException("There is a character in the key that cannot be there.");
        }
        try
        {
            if (all.Length != 64) throw new WalletException($"A Solana private key has 87 or 88 characters. There are {text.Length} now.");
            // The second half is the address, so mistakes are found.
            return all.AsSpan(32).SequenceEqual(Ed25519.PublicKey(all.AsSpan(0, 32))) ? all[..32] : throw new WalletException("There is a typing mistake in the key.");
        }
        finally { CryptographicOperations.ZeroMemory(all); }
    }
}

/// <summary>One step of a payment: a program, the accounts it works with, and what to do.</summary>
public sealed record SolInstruction(byte[] Program, (byte[] Key, bool Signs, bool Writes)[] Accounts, byte[] Data)
{
    public static SolInstruction Transfer(byte[] from, byte[] to, ulong value) => new(SolAddress.SystemProgram, [(from, true, true), (to, false, true)], [2, 0, 0, 0, .. BitConverter.GetBytes(value)]);

    public static SolInstruction WorkLimit(uint units) => new(SolAddress.Budget, [], [2, .. BitConverter.GetBytes(units)]);
    /// <summary>In millionths of a lamport for each unit of work.</summary>
    public static SolInstruction WorkPrice(ulong price) => new(SolAddress.Budget, [], [3, .. BitConverter.GetBytes(price)]);

    /// <summary>Fails instead of sending something else when the token has other decimals than this app believes.</summary>
    public static SolInstruction TransferToken(byte[] owner, byte[] from, byte[] to, byte[] mint, ulong value, int decimals) =>
        new(SolAddress.TokenProgram, [(from, false, true), (mint, false, false), (to, false, true), (owner, true, false)], [12, .. BitConverter.GetBytes(value), (byte)decimals]);

    /// <summary>Does nothing when the account is there already.</summary>
    public static SolInstruction OpenTokenAccount(byte[] payer, byte[] account, byte[] owner, byte[] mint) =>
        new(SolAddress.TokenAccounts, [(payer, true, true), (account, false, true), (owner, false, false), (mint, false, false), (SolAddress.SystemProgram, false, false), (SolAddress.TokenProgram, false, false)], [1]);
}

/// <summary>A payment with one signature, that of the wallet, which also pays the fee.</summary>
public sealed record SolTransaction(byte[] Payer, byte[] Blockhash, IReadOnlyList<SolInstruction> Steps)
{
    private static byte[] Count(int n)
    {
        var b = new List<byte>();
        for (; n >= 0x80; n >>= 7) b.Add((byte)(n | 0x80));
        b.Add((byte)n);
        return [.. b];
    }

    /// <summary>What is signed: every account once, those that sign first, then those that change, then the others.</summary>
    public byte[] Message()
    {
        var keys = new List<(byte[] Key, bool Signs, bool Writes)> { (Payer, true, true) };
        foreach (var a in Steps.SelectMany(s => s.Accounts).Concat(Steps.Select(s => (Key: s.Program, Signs: false, Writes: false))))
        {
            var i = keys.FindIndex(k => k.Key.AsSpan().SequenceEqual(a.Key));
            if (i < 0) keys.Add(a); else keys[i] = (a.Key, keys[i].Signs | a.Signs, keys[i].Writes | a.Writes);
        }
        keys = [.. keys.OrderBy(k => (k.Signs ? 0 : 2) + (k.Writes ? 0 : 1))];
        byte At(byte[] key) => (byte)keys.FindIndex(k => k.Key.AsSpan().SequenceEqual(key));
        return [(byte)keys.Count(k => k.Signs), (byte)keys.Count(k => k.Signs && !k.Writes), (byte)keys.Count(k => !k.Signs && !k.Writes),
            .. Count(keys.Count), .. keys.SelectMany(k => k.Key), .. Blockhash,
            .. Count(Steps.Count), .. Steps.SelectMany(s => (byte[])[At(s.Program), .. Count(s.Accounts.Length), .. s.Accounts.Select(a => At(a.Key)), .. Count(s.Data.Length), .. s.Data])];
    }

    /// <summary>The signed payment, and its signature, which is also its number.</summary>
    public (byte[] Raw, string Id) Sign(ReadOnlySpan<byte> seed)
    {
        var m = Message();
        if (m[0] != 1 || !Ed25519.PublicKey(seed).AsSpan().SequenceEqual(Payer)) throw new CryptographicException("Wrong key");
        var sig = Ed25519.Sign(seed, m);
        return ([1, .. sig, .. m], Base58.Encode(sig));
    }
}
