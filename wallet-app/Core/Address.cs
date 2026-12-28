// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet;

public sealed record Network(string Chain, string Hrp, string Folder, bool Practice)
{
    public static readonly Network Main = new("main", "gem", "", false);
    public static readonly Network Test = new("test", "tgem", "testnet3", false);
    /// <summary>A private chain on this computer only. Blocks are easy to mine and the coins are worth nothing.</summary>
    public static readonly Network Local = new("regtest", "gemrt", "regtest", true);

    /// <summary>Seconds between blocks, and blocks before mined coins can be spent. The test network had one-minute
    /// blocks from its block 215 to 269 only, to try staking; see nFastHeight in src/kernel/chainparams.cpp.</summary>
    public int BlockSeconds => 300;
    public int Maturity => 100;

    /// <summary>The first block with vault addresses (gem2z...), as nVaultHeight in src/kernel/chainparams.cpp.</summary>
    public int VaultHeight => Chain switch { "main" => 1500, "test" => 400, _ => PracticeVaultHeight };
    /// <summary>For tests of the practice network: what its node got with -vaultheight.</summary>
    public static int PracticeVaultHeight { get; set; }

    /// <summary>Whether vault addresses work on this network now. Before their first block anyone could take coins sent to one,
    /// so the app neither shows nor pays them until a node has said that the chain is there.</summary>
    public bool Vaults => _heights.GetValueOrDefault(Chain) >= VaultHeight;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _heights = [];
    /// <summary>Called with the height of the chain whenever a node says it.</summary>
    public void Reached(int height) => _heights.AddOrUpdate(Chain, height, (_, old) => Math.Max(old, height));

    /// <summary>Whether the main network has its first block. scripts/launch-genesis.js sets it to true on launch day, together
    /// with the block in src/kernel/chainparams.cpp and the phone apps. From then on every app starts on the main network.</summary>
    public static readonly bool Launched = true;
    public static Network Default => Launched ? Main : Test;

    /// <summary>The network an app starts on: <see cref="Default"/>, unless it is started with --network. The main network
    /// cannot be chosen until its first block is mined.</summary>
    public static Network FromArgs(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++) if (args[i] == "--network") return args[i + 1] switch { "practice" => Local, "test" => Test, _ => Default };
        return Default;
    }

    /// <summary>The public computer that a new node, phone or explorer link of this network goes to first. Null: none.</summary>
    public string? MeetingPoint => Chain switch { "main" => "main.bitgem.org", "test" => "testnet.bitgem.org", _ => null };
}

/// <summary>Where a person can thank the developers of Bitgem. A key is the same on every network, only the first letters of its address differ.</summary>
public static class Donation
{
    private const string Given = "gem1z26r76790fkrrkq0npf6e9w8wu4g2hy207c0j5a47p9deug42zamsvkhr82";
    public static string AddressOn(Network net) => Bech32m.Encode(net.Hrp, Bech32m.Decode(Given, Network.Main));
}

/// <summary>Bitgem addresses: witness version 2, 32 bytes, bech32m (BIP 350). A vault (gem2z...) is witness version 5: bech32m with
/// the prefix gem2 and the symbol z, written without the 1 that follows a prefix, see src/key_io.cpp.</summary>
public static class Bech32m
{
    private const string Chars = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const uint Const = 0x2bc830a3;

    private static uint Polymod(IEnumerable<int> values)
    {
        ReadOnlySpan<uint> gen = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        uint c = 1;
        foreach (var v in values)
        {
            var top = c >> 25;
            c = (c & 0x1ffffff) << 5 ^ (uint)v;
            for (int i = 0; i < 5; i++) if ((top >> i & 1) != 0) c ^= gen[i];
        }
        return c;
    }

    private static IEnumerable<int> Expand(string hrp) => hrp.Select(c => c >> 5).Append(0).Concat(hrp.Select(c => c & 31));

    public static string Encode(string hrp, ReadOnlySpan<byte> hash32) => EncodeSegwit(hrp, 2, hash32);
    public static string EncodeVault(string hrp, ReadOnlySpan<byte> hash32) => EncodeSegwit(hrp + "2", 2, hash32).Remove(hrp.Length + 1, 1);
    public static bool IsVault(string address, Network net) => address.Trim().StartsWith(net.Hrp + "2", StringComparison.OrdinalIgnoreCase);

    /// <summary>The key hash of an address of either kind.</summary>
    public static (byte[] Hash, bool Vault) Read(string address, Network net)
    {
        if (!IsVault(address, net)) return (Decode(address, net), false);
        var a = address.Trim();
        var (version, hash) = DecodeSegwit(a.Insert(net.Hrp.Length + 1, "1"), net.Hrp + "2");
        if (version != 2 || hash.Length != 32) throw new WalletException("This kind of address is not supported.");
        if (!net.Vaults) throw new WalletException(net.VaultHeight == int.MaxValue ? "Vault addresses do not work on this network yet." : $"Vault addresses work from block {net.VaultHeight.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} on.");
        return (hash, true);
    }

    /// <summary>Any witness version. Version 0 has the older check of BIP 173.</summary>
    public static string EncodeSegwit(string hrp, int version, ReadOnlySpan<byte> program)
    {
        var data = new List<int> { version };
        int acc = 0, bits = 0;
        foreach (var b in program)
        {
            acc = (acc << 8 | b) & 0xfff;
            for (bits += 8; bits >= 5; bits -= 5) data.Add(acc >> (bits - 5) & 31);
        }
        if (bits > 0) data.Add(acc << (5 - bits) & 31);
        var mod = Polymod(Expand(hrp).Concat(data).Concat(new int[6])) ^ (version == 0 ? 1 : Const);
        for (int i = 0; i < 6; i++) data.Add((int)(mod >> 5 * (5 - i) & 31));
        return hrp + "1" + string.Concat(data.Select(v => Chars[v]));
    }

    /// <summary>The 32-byte key hash of an address. Throws <see cref="WalletException"/> that says what is wrong.</summary>
    public static byte[] Decode(string address, Network net)
    {
        var a = address.Trim();
        if (a.Length == 0) throw new WalletException("Enter an address.");
        if (a != a.ToLowerInvariant() && a != a.ToUpperInvariant()) throw new WalletException("The address mixes capital and small letters.");
        a = a.ToLowerInvariant();
        if (IsVault(a, net)) { Read(a, net); throw new WalletException($"A vault address cannot be used here. Use one that starts with {net.Hrp}1z."); }
        int sep = a.LastIndexOf('1');
        if (sep < 1 || sep + 7 > a.Length) throw new WalletException($"This is not a Bitgem address. It starts with {net.Hrp}1z.");
        var hrp = a[..sep];
        if (hrp != net.Hrp)
        {
            throw new WalletException(new[] { Network.Main, Network.Test, Network.Local }.Any(n => n.Hrp == hrp)
                ? $"This address belongs to another Bitgem network. Here an address starts with {net.Hrp}1z."
                : $"This is not a Bitgem address. It starts with {net.Hrp}1z.");
        }
        var (version, program) = DecodeSegwit(a, hrp);
        return version == 2 && program.Length == 32 ? program : throw new WalletException("This kind of address is not supported.");
    }

    /// <summary>The witness version and program of an address that starts with <paramref name="hrp"/> and 1.</summary>
    public static (int Version, byte[] Program) DecodeSegwit(string address, string hrp)
    {
        if (address != address.ToLowerInvariant() && address != address.ToUpperInvariant()) throw new WalletException("The address mixes capital and small letters.");
        var data = address.ToLowerInvariant()[(hrp.Length + 1)..].Select(c => Chars.IndexOf(c)).ToArray();
        if (address.Length > 90 || data.Length < 8 || data.Contains(-1) || Polymod(Expand(hrp).Concat(data)) != (data[0] == 0 ? 1 : Const)) throw new WalletException("There is a typing mistake in the address.");
        var result = new List<byte>();
        int acc = 0, bits = 0;
        foreach (var v in data[1..^6])
        {
            acc = (acc << 5 | v) & 0xfff;
            bits += 5;
            if (bits >= 8) { bits -= 8; result.Add((byte)(acc >> bits)); }
        }
        if (bits >= 5 || (acc & ((1 << bits) - 1)) != 0 || data[0] > 16 || result.Count is < 2 or > 40) throw new WalletException("This kind of address is not supported.");
        return (data[0], [.. result]);
    }
}

/// <summary>Amounts are whole numbers of the smallest unit: 1 GEM = 100,000,000.</summary>
public static class Amount
{
    public const long Coin = 100_000_000, Max = 44_000_000 * Coin;
    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    public static string Format(long v) => (v / (decimal)Coin).ToString("#,##0.00000000", Inv);
    public static string Short(long v) => (Math.Truncate(v / (decimal)Coin * 100) / 100).ToString("#,##0.00", Inv);

    public static long Parse(string text)
    {
        var t = text.Trim();
        // One comma and no point: a decimal comma cannot be told from a thousands separator.
        if (t.Contains(',')) throw new WalletException("Use a point for decimals and no commas, for example 1250.5");
        if (!decimal.TryParse(t, System.Globalization.NumberStyles.AllowDecimalPoint, Inv, out var d) || d <= 0) throw new WalletException("Enter an amount, for example 10 or 0.25");
        if (d > 44_000_000) throw new WalletException("That is more than all GEM that will ever exist.");
        if (d * Coin != Math.Truncate(d * Coin)) throw new WalletException("GEM has at most 8 decimals.");
        return (long)(d * Coin);
    }

    public static long FromGem(decimal d) => (long)Math.Round(d * Coin);
}
