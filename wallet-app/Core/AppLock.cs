// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Security.Cryptography;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>The password of Bitgem Miner, on the computer where the engine runs: here, or on the VPS (<see cref="Vps.Lock"/>).</summary>
public interface IAppLock
{
    bool Exists { get; }
    /// <summary>These throw <see cref="WalletException"/> when it is not the password.</summary>
    Task OpenAsync(string password);
    /// <summary>Before an address is freed.</summary>
    Task AllowAsync(string password);
    /// <summary>A new password. The old one is needed when there is one.</summary>
    Task SetAsync(string old, string password);
    void Forget();
}

/// <summary>
/// The password that opens the window of Bitgem Miner, made the way of the wallet file's: PBKDF2-HMAC-SHA512. The file only
/// holds a check of it. It keeps people away from the settings; it encrypts nothing, so that mining and signing can start and
/// go on without anybody at the computer.
/// </summary>
public sealed class AppLock(string path) : IAppLock
{
    private sealed record Saved(int Version, int Iterations, byte[] Salt, byte[] Check);
    public bool Exists => File.Exists(path);

    public void Set(string password)
    {
        Vault.CheckNew(password);
        var salt = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(new Saved(1, Vault.Iterations, salt, Check(password, salt, Vault.Iterations))));
        File.Move(path + ".new", path, true);
    }

    /// <summary>Throws <see cref="WalletException"/> when it is not the password.</summary>
    public void Open(string password)
    {
        Saved? s;
        try { s = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)); }
        catch (JsonException) { s = null; }
        if (s is null || s.Version != 1 || s.Iterations is < 1 or > Vault.MaxIterations || s.Salt is null || s.Check is null) throw new WalletException("The password file is damaged. Start again with a new password.");
        if (!CryptographicOperations.FixedTimeEquals(Check(password, s.Salt, s.Iterations), s.Check)) throw new WalletException("The password is not correct.");
    }

    public Task OpenAsync(string password) => Task.Run(() => Open(password));
    public Task AllowAsync(string password) => OpenAsync(password);
    public Task SetAsync(string old, string password) => Task.Run(() => { if (Exists) Open(old); Set(password); });

    public void Forget() => File.Delete(path);

    private static byte[] Check(string password, byte[] salt, int iterations)
    {
        var key = Vault.Stretch(password, salt, iterations);
        try { return SHA256.HashData(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
