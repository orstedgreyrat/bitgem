// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bitgem.Wallet;

/// <summary>
/// Bitgem Miner and the wallet on a phone in the same local network, joined by a QR code. The code holds the address of this
/// computer and a key for this one time, so nobody else in the network can read or change what the two say. The phone
/// gives the address of its wallet; for a validator it also gives the validator's two keys, which cannot move the bond, and
/// signs and sends the payment itself. Recovery words never leave the phone. The other half is Link.kt.
/// </summary>
public sealed class PhoneLink : IDisposable
{
    public const string Prefix = "bitgem:m/";
    private const int MaxFrame = 65536;
    private readonly TcpListener _listener;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(16);
    private readonly CancellationTokenSource _stop = new();
    private readonly ValidatorService _validator;
    private readonly ValidatorRequest? _bond;

    /// <summary>What the QR code says.</summary>
    public string Text { get; }
    public DateTime Until { get; } = DateTime.UtcNow.AddMinutes(5);
    /// <summary>A phone with the right code is here.</summary>
    public bool Joined { get; private set; }
    /// <summary>The address that the phone gave, when connecting.</summary>
    public string? Address { get; private set; }
    /// <summary>It did what it was opened for.</summary>
    public bool Done { get; private set; }
    /// <summary>What went wrong last, or null.</summary>
    public string? Problem { get; private set; }

    /// <param name="bond">The validator that the phone shall make, or null to only connect.</param>
    public PhoneLink(ValidatorService validator, ValidatorRequest? bond)
    {
        (_validator, _bond) = (validator, bond);
        var hosts = LocalAddresses();
        if (hosts.Count == 0) throw new WalletException("This PC is not in a local network. Connect it to the same Wi-Fi or router as your phone.");
        _listener = new TcpListener(IPAddress.Any, 0);
        try { _listener.Start(); } catch (SocketException e) { throw new WalletException(e.Message); }
        Text = $"{Prefix}{string.Join(',', hosts)}:{((IPEndPoint)_listener.LocalEndpoint).Port}/{Convert.ToBase64String(_key).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        _stop.CancelAfter(TimeSpan.FromMinutes(5));
        _ = Task.Run(ServeAsync);
    }

    /// <summary>The addresses of this computer that have a router, at most two: that is what fits in the code.</summary>
    private static List<string> LocalAddresses() => [.. NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .Select(n => n.GetIPProperties())
        .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
        .SelectMany(p => p.UnicastAddresses).Select(u => u.Address).Where(IsPrivate).Select(a => a.ToString()).Distinct().Take(2)];

    private static bool IsPrivate(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is var b
        && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and < 32);

    private async Task ServeAsync()
    {
        try
        {
            while (!Done)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                try { await TalkAsync(client.GetStream()); }
                // Something else in the network, or a phone that left: the code stays good for the right one.
                catch (Exception e) when (e is IOException or CryptographicException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { }
                finally { Joined = false; }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally { _listener.Stop(); }
    }

    private async Task TalkAsync(NetworkStream s)
    {
        int count = 0;
        async Task<JsonObject> Hear(int seconds)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            var head = new byte[4];
            await s.ReadExactlyAsync(head, limit.Token);
            int size = BinaryPrimitives.ReadInt32BigEndian(head);
            if (size is < 28 or > MaxFrame) throw new IOException("Not a message of this kind");
            var box = new byte[size];
            await s.ReadExactlyAsync(box, limit.Token);
            return JsonNode.Parse(Open(_key, 'w', count, box)) as JsonObject ?? throw new JsonException();
        }
        async Task Say(JsonObject o)
        {
            var box = Seal(_key, 'm', count++, JsonSerializer.SerializeToUtf8Bytes(o));
            var frame = new byte[4 + box.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, box.Length);
            box.CopyTo(frame, 4);
            await s.WriteAsync(frame, _stop.Token);
        }

        await Hear(5);
        (Joined, Problem) = (true, null);
        var ask = new JsonObject { ["net"] = _validator.Net.Chain, ["what"] = _bond is null ? "connect" : "bond" };
        if (_bond is { } b) (ask["owner"], ask["days"], ask["commission"], ask["renew"], ask["name"], ask["reward"], ask["gem"]) = (b.Address, b.Days, b.Commission, b.Renew, b.Name, b.RewardTo, b.Gem);
        await Say(ask);

        byte[]? sign = null, pay = null;
        try
        {
            while (true)
            {
                var m = await Hear(300);
                try
                {
                    if (_bond is null)
                    {
                        var address = (string?)m["address"] ?? "";
                        Bech32m.Decode(address, _validator.Net);
                        await Say(new() { ["ok"] = true });
                        (Address, Done) = (address, true);
                        return;
                    }
                    if (m["sent"] is not null && sign is not null && pay is not null)
                    {
                        await _validator.TakeSeedsAsync(sign, pay, _bond.Address, true);
                        await Say(new() { ["ok"] = true });
                        Done = true;
                        return;
                    }
                    (sign, pay) = (Convert.FromHexString((string)m["sign"]!), Convert.FromHexString((string)m["pay"]!));
                    var made = await _validator.BondForPhoneAsync(sign, pay, _bond);
                    if (made["have"] is not null)
                    {
                        // The bond is on the chain or on its way: only the keys were missing here.
                        await _validator.TakeSeedsAsync(sign, pay, _bond.Address, false);
                        Done = true;
                    }
                    await Say(made);
                    if (Done) return;
                }
                catch (Exception e) when (e is WalletException or RpcException or HttpRequestException)
                {
                    Problem = e is HttpRequestException ? "The Bitgem node does not answer" : e.Message;
                    await Say(new() { ["error"] = Problem });
                    return;
                }
            }
        }
        finally { if (sign is not null) CryptographicOperations.ZeroMemory(sign); if (pay is not null) CryptographicOperations.ZeroMemory(pay); }
    }

    // The direction and the number of the message are part of the seal, so none can be sent back or used twice.
    private static byte[] Tag(char from, int number) => System.Text.Encoding.ASCII.GetBytes($"bitgem-link-1|{from}|{number}");

    internal static byte[] Seal(byte[] key, char from, int number, byte[] plain)
    {
        var box = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(box.AsSpan(0, 12));
        using var g = new AesGcm(key, 16);
        g.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length), Tag(from, number));
        return box;
    }

    internal static byte[] Open(byte[] key, char from, int number, byte[] box)
    {
        var plain = new byte[box.Length - 28];
        using var g = new AesGcm(key, 16);
        g.Decrypt(box.AsSpan(0, 12), box.AsSpan(12, plain.Length), box.AsSpan(12 + plain.Length), plain, Tag(from, number));
        return plain;
    }

    public void Dispose() { _stop.Cancel(); _listener.Stop(); }
}
