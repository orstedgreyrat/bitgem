// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bitgem.Wallet;

public sealed class WalletInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Color { get; set; } = "emerald";
    /// <summary>The secret of the recovery words or the private key, encrypted again so that it is never in memory while the app is only open.</summary>
    public byte[] Secret { get; set; } = [];
    /// <summary>Made from one private key: it has one address and no recovery words.</summary>
    public bool SingleKey { get; set; }
    /// <summary>For a wallet made from a private key: "gem", "btc", "trx", "sol", or "evm" for Ethereum type networks.</summary>
    public string KeyNetwork { get; set; } = "gem";
    [JsonIgnore] public bool HasGem => !SingleKey || KeyNetwork == "gem";
    [JsonIgnore] public bool HasEvm => !SingleKey || KeyNetwork == "evm";
    [JsonIgnore] public bool HasBtc => !SingleKey || KeyNetwork == "btc";
    public bool Has(CoinNetwork n) => !SingleKey || KeyNetwork == n.Kind;
    /// <summary>12 or 24, or 0 for a wallet made from a private key.</summary>
    [JsonIgnore] public int WordCount => SingleKey ? 0 : (Secret.Length - 28) * 3 / 4;
    public DateTimeOffset Created { get; set; }
    /// <summary>Restored or imported: the coins can be older than this file.</summary>
    public bool Restored { get; set; }
    public uint NextReceive { get; set; }
    public uint NextChange { get; set; }
    public Dictionary<string, string> Notes { get; set; } = [];
    /// <summary>The Bitgem addresses that have or had coins, or that the person made, each with a name. In the order in which they came.</summary>
    public List<AccountInfo> Accounts { get; set; } = [];
    /// <summary>Coins that the person switched on or off for the Home page.</summary>
    public Dictionary<string, bool> Shown { get; set; } = [];
    /// <summary>Tokens that the person added.</summary>
    public List<TokenInfo> Tokens { get; set; } = [];
    /// <summary>The activity on all networks but Bitgem and Bitcoin.</summary>
    public List<EvmEntry> Evm { get; set; } = [];
    /// <summary>The last balance that <see cref="Evm"/> explains, by coin.</summary>
    public Dictionary<string, BigInteger> Seen { get; set; } = [];
    /// <summary>Contract calls of this wallet on Bitgem, newest first.</summary>
    public List<CallNote> Calls { get; set; } = [];
    /// <summary>Token contracts on Bitgem that this wallet shows.</summary>
    public List<GemToken> GemTokens { get; set; } = [];
    public BtcInfo Btc { get; set; } = new();
    /// <summary>The address of the vault (gem2z...), so that its slow keys are made once. The recovery words give it again.</summary>
    public string VaultAddress { get; set; } = "";
    /// <summary>The block of those balances, by network.</summary>
    public Dictionary<string, long> SeenBlock { get; set; } = [];
    /// <summary>0: what is written here about other networks is from their test networks, which the first versions used. 1: from the real ones.</summary>
    public int Networks { get; set; }

    internal void LeaveTestNetworks()
    {
        if (Networks >= 1) return;
        (Networks, Btc, Evm, Seen, SeenBlock, Tokens) = (1, new(), [], [], [], []);
    }
}

/// <summary>An address of a wallet that the person sees as an account.</summary>
public sealed class AccountInfo
{
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Made or named by the person: shown without coins too.</summary>
    public bool Kept { get; set; }
}

public sealed record TokenInfo(string Net, string Contract, string Name, string Symbol, int Decimals);

/// <summary>BigInteger as text: JSON numbers lose digits in many programs.</summary>
internal sealed class BigIntegerText : JsonConverter<BigInteger>
{
    public override BigInteger Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => BigInteger.Parse(r.GetString()!, System.Globalization.CultureInfo.InvariantCulture);
    public override void Write(Utf8JsonWriter w, BigInteger v, JsonSerializerOptions o) => w.WriteStringValue(v.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// The file with all wallets, encrypted with the app password:
/// PBKDF2-HMAC-SHA512 makes the key and AES-256-GCM encrypts and detects changes.
/// </summary>
public sealed class Vault : IDisposable
{
    public const int MinPassword = 8;
    internal const int Iterations = 600_000, MaxIterations = 20_000_000;
    private static readonly byte[] FileTag = "Bitgem wallet file v1"u8.ToArray();
    private sealed record Header(int Version, int Iterations, byte[] Salt, byte[] Data);

    private static readonly JsonSerializerOptions Json = new() { Converters = { new BigIntegerText() } };

    private readonly string _path;
    private byte[] _salt, _key;
    private int _iterations;
    /// <summary>What the file on the disk is locked with, and the wallets that this app has seen: Bitgem Wallet and Bitgem Miner
    /// can both add one while the other is open.</summary>
    private byte[] _fileSalt = [], _fileKey = [];
    private readonly HashSet<string> _known = [];
    public List<WalletInfo> Wallets { get; private set; } = [];

    private Vault(string path, byte[] salt, int iterations, byte[] key) => (_path, _salt, _iterations, _key) = (path, salt, iterations, key);

    public static Vault Create(string path, string password)
    {
        if (File.Exists(path)) throw new WalletException("A wallet file already exists.");
        CheckNew(password);
        var salt = RandomNumberGenerator.GetBytes(32);
        var v = new Vault(path, salt, Iterations, Stretch(password, salt, Iterations));
        v.Save();
        return v;
    }

    /// <summary>A new wallet file with the wallets of another one, which stays as it is. Same password. Nothing is made when that is wrong.</summary>
    public static Vault Bring(string path, string from, string password)
    {
        Open(from, password).Dispose();
        var v = Create(path, password);
        if (v.CopyFrom(from, password)) return v;
        v.Dispose();
        File.Delete(path);
        throw new WalletException("The wallets could not be copied. Try again.");
    }

    public static Vault Open(string path, string password)
    {
        Header h;
        try { h = JsonSerializer.Deserialize<Header>(File.ReadAllBytes(path))!; }
        catch (JsonException) { throw new WalletException("The wallet file is damaged. Restore your wallets with their recovery words."); }
        if (h.Version != 1) throw new WalletException("This wallet file was made by a newer version of the app.");
        if (h.Iterations is < 1 or > MaxIterations || h.Salt is null || h.Data is null) throw new WalletException("The wallet file is damaged. Restore your wallets with their recovery words.");
        var key = Stretch(password, h.Salt, h.Iterations);
        byte[] plain;
        try { plain = Decrypt(key, h.Data, FileTag); }
        catch (CryptographicException) { throw new WalletException("The password is not correct."); }
        var v = new Vault(path, h.Salt, h.Iterations, key);
        v.Wallets = JsonSerializer.Deserialize<List<WalletInfo>>(plain, Json)!;
        foreach (var w in v.Wallets) { w.LeaveTestNetworks(); v._known.Add(w.Id); }
        (v._fileSalt, v._fileKey) = ([.. h.Salt], [.. key]);
        return v;
    }

    public bool IsPassword(string password)
    {
        var key = Stretch(password, _salt, _iterations);
        try { return CryptographicOperations.FixedTimeEquals(key, _key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public WalletInfo Add(string name, string color, ReadOnlySpan<byte> secret, bool restored, bool singleKey = false, string keyNetwork = "gem")
    {
        name = CheckName(name);
        foreach (var other in Wallets)
        {
            var e = Entropy(other);
            var same = other.SingleKey == singleKey && other.KeyNetwork == keyNetwork && e.AsSpan().SequenceEqual(secret);
            CryptographicOperations.ZeroMemory(e);
            if (same) throw new WalletException($"{(singleKey ? "This key belongs" : "These words belong")} to \"{other.Name}\", which is already here.");
        }
        var w = new WalletInfo { Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), Name = name, Color = color, Created = DateTimeOffset.UtcNow, Restored = restored, SingleKey = singleKey, KeyNetwork = keyNetwork, Networks = 1 };
        w.Secret = Encrypt(_key, secret, Encoding.ASCII.GetBytes(w.Id));
        Wallets.Add(w);
        try { Save(); } catch { Wallets.Remove(w); throw; }
        return w;
    }

    /// <summary>Copies the wallets of another wallet file with the same password that are not here yet. That file is only read.
    /// False when it has another password or cannot be read.</summary>
    public bool CopyFrom(string path, string password)
    {
        Vault from;
        try { from = Open(path, password); }
        catch (Exception e) when (e is WalletException or IOException or UnauthorizedAccessException) { return false; }
        using (from)
        {
            var before = Wallets;
            var all = Wallets.ToList();
            foreach (var w in from.Wallets)
            {
                var secret = from.Entropy(w);
                try
                {
                    var here = all.Any(o =>
                    {
                        if (o.SingleKey != w.SingleKey || o.KeyNetwork != w.KeyNetwork) return o.Id == w.Id;
                        var e = Entropy(o);
                        try { return o.Id == w.Id || e.AsSpan().SequenceEqual(secret); }
                        finally { CryptographicOperations.ZeroMemory(e); }
                    });
                    if (here) continue;
                    w.Secret = Encrypt(_key, secret, Encoding.ASCII.GetBytes(w.Id));
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
                var name = w.Name;
                for (int i = 2; all.Any(o => o.Name.Equals(w.Name, StringComparison.OrdinalIgnoreCase)); i++) w.Name = $"{name[..Math.Min(name.Length, 20)]} {i}";
                // The other file belongs to another chain of GEM: its contracts are not on this one, and coins are looked for again.
                (w.Calls, w.GemTokens, w.Restored) = ([], [], true);
                all.Add(w);
            }
            if (all.Count == before.Count) return true;
            Wallets = all;
            try { Save(); } catch { Wallets = before; throw; }
            return true;
        }
    }

    public string CheckName(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 24) throw new WalletException("Give the wallet a name of 1 to 24 letters.");
        if (Wallets.Any(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new WalletException("Another wallet already has this name.");
        return name;
    }

    /// <summary>The secret bytes behind the recovery words, or the private key itself. The caller wipes them.</summary>
    public byte[] Entropy(WalletInfo w) => Decrypt(_key, w.Secret, Encoding.ASCII.GetBytes(w.Id));

    public KeyTree Keys(WalletInfo w)
    {
        var e = Entropy(w);
        try { return new KeyTree(e, w.SingleKey); }
        finally { CryptographicOperations.ZeroMemory(e); }
    }

    public void ChangePassword(string current, string next)
    {
        if (!IsPassword(current)) throw new WalletException("The current password is not correct.");
        CheckNew(next);
        var salt = RandomNumberGenerator.GetBytes(32);
        var key = Stretch(next, salt, Iterations);
        var secrets = Wallets.Select(w =>
        {
            var e = Entropy(w);
            try { return Encrypt(key, e, Encoding.ASCII.GetBytes(w.Id)); }
            finally { CryptographicOperations.ZeroMemory(e); }
        }).ToList();
        var old = (_salt, _key, _iterations, Secrets: Wallets.Select(w => w.Secret).ToList());
        (_salt, _key, _iterations) = (salt, key, Iterations);
        for (int i = 0; i < secrets.Count; i++) Wallets[i].Secret = secrets[i];
        try { Save(); }
        catch
        {
            (_salt, _key, _iterations) = (old._salt, old._key, old._iterations);
            // One that another app added meanwhile is still in the file, and is read again the next time.
            foreach (var w in Wallets.Skip(secrets.Count)) _known.Remove(w.Id);
            Wallets = [.. Wallets.Take(secrets.Count)];
            for (int i = 0; i < secrets.Count; i++) Wallets[i].Secret = old.Secrets[i];
            throw;
        }
        CryptographicOperations.ZeroMemory(old._key);
    }

    /// <summary>Write to a new file first, so that a crash or a full disk never destroys the wallets.</summary>
    public void Save()
    {
        lock (_path)
        {
            // Work that was still going on while the app locked. The key is gone, and writing without it would destroy the file.
            if (Closed) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var gate = Gate();
            TakeNew();
            var plain = JsonSerializer.SerializeToUtf8Bytes(Wallets, Json);
            var file = JsonSerializer.SerializeToUtf8Bytes(new Header(1, _iterations, _salt, Encrypt(_key, plain, FileTag)));
            CryptographicOperations.ZeroMemory(plain);
            var tmp = _path + ".new";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { f.Write(file); f.Flush(true); }
            File.Move(tmp, _path, true);
            if (!_fileKey.AsSpan().SequenceEqual(_key)) { CryptographicOperations.ZeroMemory(_fileKey); (_fileSalt, _fileKey) = ([.. _salt], [.. _key]); }
            foreach (var w in Wallets) _known.Add(w.Id);
        }
    }

    /// <summary>Only one app writes at a time.</summary>
    private FileStream Gate()
    {
        for (int i = 0; ; i++)
            try { return new(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (i < 60) { Thread.Sleep(50); }
    }

    /// <summary>Wallets that another app added to the file since this one read it. Without this, saving would lose them.</summary>
    private void TakeNew()
    {
        if (_fileKey.Length == 0 || !File.Exists(_path)) return;
        List<WalletInfo> there;
        try
        {
            var h = JsonSerializer.Deserialize<Header>(File.ReadAllBytes(_path))!;
            if (!h.Salt.AsSpan().SequenceEqual(_fileSalt)) throw new IOException("The password of the wallets was changed in another app. Close this app and open it again.");
            there = JsonSerializer.Deserialize<List<WalletInfo>>(Decrypt(_fileKey, h.Data, FileTag), Json)!;
        }
        catch (Exception e) when (e is JsonException or CryptographicException) { throw new IOException("The wallet file was changed by another program."); }
        var fresh = there.Where(w => !_known.Contains(w.Id)).ToList();
        foreach (var w in fresh.Where(_ => !_fileKey.AsSpan().SequenceEqual(_key)))
        {
            var tag = Encoding.ASCII.GetBytes(w.Id);
            var e = Decrypt(_fileKey, w.Secret, tag);
            w.Secret = Encrypt(_key, e, tag);
            CryptographicOperations.ZeroMemory(e);
        }
        if (fresh.Count > 0) Wallets = [.. Wallets, .. fresh];
        foreach (var w in Wallets)
            if (there.FirstOrDefault(o => o.Id == w.Id) is { } o && !ReferenceEquals(o, w))
            {
                (w.NextReceive, w.NextChange) = (Math.Max(w.NextReceive, o.NextReceive), Math.Max(w.NextChange, o.NextChange));
                foreach (var (id, note) in o.Notes) w.Notes.TryAdd(id, note);
                foreach (var a in o.Accounts) if (w.Accounts.All(m => m.Address != a.Address)) w.Accounts.Add(a);
            }
    }

    public bool Closed { get; private set; }
    public void Dispose()
    {
        lock (_path) { Closed = true; CryptographicOperations.ZeroMemory(_key); CryptographicOperations.ZeroMemory(_fileKey); }
    }

    public static void CheckNew(string password)
    {
        if (password.Length < MinPassword) throw new WalletException($"Use at least {MinPassword} characters.");
    }

    internal static byte[] Stretch(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password.Normalize(NormalizationForm.FormKC), salt, iterations, HashAlgorithmName.SHA512, 32);

    private static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plain, byte[] tag)
    {
        var box = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length), tag);
        return box;
    }

    private static byte[] Decrypt(byte[] key, byte[] box, byte[] tag)
    {
        if (box.Length < 28) throw new CryptographicException("Too short");
        var plain = new byte[box.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(box.AsSpan(0, 12), box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length), plain, tag);
        return plain;
    }
}
