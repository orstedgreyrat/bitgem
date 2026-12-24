// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bitgem.Wallet;

// Pools of validators (docs/POOL.md, section 10). A validator may open a pool of its own and take a small fee. The members
// keep a share chain apart from the open pool; every share pays the fee, so nobody can change it for a pool that runs.
// Members of any pool pass on what they know about the others: that is the board.

/// <summary>What a validator says about its pool, signed with the validator's key.</summary>
/// <param name="Validator">The validator's id, the hash of its key.</param>
/// <param name="Fee">Percent of each pool block for <paramref name="PayTo"/>.</param>
/// <param name="Speed">Hashes a second of the whole pool.</param>
public sealed record PoolOffer(string Validator, int Fee, string PayTo, long Time, bool Open, int Members, long Speed, string Key, string Signature)
{
    public const int MaxFee = 5;
    /// <summary>An offer is good for this many seconds; an open pool renews it all the time.</summary>
    public const int Lasts = 900;

    /// <summary>Names the share chain of this pool. Another fee is another pool.</summary>
    [JsonIgnore] public string Tag => TagOf(Validator, Fee, PayTo);
    public static string TagOf(string validator, int fee, string payTo) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"bitgem-pool 1|{validator}|{fee}|{payTo}")))[..32];

    private byte[] Digest(Network net) => SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"bitgem-pool-offer 1|{net.Hrp}|{Validator}|{Fee}|{PayTo}|{Time}|{(Open ? 1 : 0)}|{Members}|{Speed}")));

    public static PoolOffer Make(Network net, PoolKey key, int fee, bool open, int members, long speed, long after = 0)
    {
        // Always newer than the last one, also within the same second.
        var o = new PoolOffer(key.Id, fee, key.PayTo, Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), after + 1), open, members, speed, "", "");
        var (signature, pub) = Mldsa.Sign(Convert.FromHexString(key.Seed), o.Digest(net));
        return o with { Key = Convert.ToHexStringLower(pub), Signature = Convert.ToHexStringLower(signature) };
    }

    [JsonIgnore] public bool Fresh => Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Time) < Lasts;

    /// <summary>Whether the validator's key signed exactly this for this network, just now.</summary>
    public bool Right(Network net)
    {
        if (Validator?.Length != 64 || PayTo is null || Fee is < 0 or > MaxFee || Members < 0 || Speed < 0 || !Fresh || Key?.Length != Mldsa.PublicKeySize * 2 || Signature?.Length != Mldsa.SignatureSize * 2) return false;
        try
        {
            var pub = Convert.FromHexString(Key);
            Bech32m.Decode(PayTo, net);
            return PayTo == PayTo.ToLowerInvariant() && Convert.ToHexStringLower([.. SHA256.HashData(pub).Reverse()]) == Validator && Mldsa.Verify(Convert.FromHexString(Signature), Digest(net), pub);
        }
        catch (Exception e) when (e is FormatException or WalletException or DllNotFoundException) { return false; }
    }
}

/// <summary>What a validator needs to open a pool.</summary>
/// <param name="PayTo">Gets the fee: the reward address of the validator.</param>
public sealed record PoolKey(string Seed, string Id, string PayTo);

/// <summary>The pools that validators have open now, as heard from other members.</summary>
public sealed class PoolBoard(Network net, Func<string, Task<string?>> nameOf)
{
    private const int MaxOffers = 200, MaxHosts = 16;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (PoolOffer Offer, string Name)> _offers = [];
    private readonly Dictionary<string, (string? Name, DateTime At)> _names = [];
    /// <summary>For each pool the members that can be reached.</summary>
    private readonly Dictionary<string, Dictionary<string, DateTime>> _hosts = [];
    private readonly string _me = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>The pool that this computer is in and takes members for.</summary>
    public string Serving { get; set; } = "";

    /// <summary>Whether other members can connect to this computer; null while nobody has tried.</summary>
    public bool? Reachable { get; private set; }

    /// <summary>The list of an engine on another computer; null: this one asks around itself.</summary>
    internal void Show(List<(PoolOffer Offer, string Name)>? offers, bool? reachable) => (_shown, Reachable) = (offers, reachable);
    private List<(PoolOffer Offer, string Name)>? _shown;

    public List<(PoolOffer Offer, string Name)> Open
    {
        get { if (_shown is { } shown) return [.. shown]; lock (_lock) return [.. _offers.Values.Where(o => o.Offer is { Open: true, Fresh: true }).OrderByDescending(o => o.Offer.Members).ThenBy(o => o.Name, StringComparer.Ordinal)]; }
    }

    /// <summary>Takes an offer when it is signed by a validator that this node knows, and newer than the one here.</summary>
    public async Task<bool> TakeAsync(PoolOffer o)
    {
        lock (_lock)
        {
            foreach (var old in _offers.Where(x => !x.Value.Offer.Fresh).Select(x => x.Key).ToList()) _offers.Remove(old);
            if (o.Validator is null || _offers.TryGetValue(o.Validator, out var known) && known.Offer.Time >= o.Time || !_offers.ContainsKey(o.Validator) && _offers.Count >= MaxOffers) return false;
        }
        if (!o.Right(net)) return false;
        (string? Name, DateTime At) name;
        lock (_lock) _names.TryGetValue(o.Validator, out name);
        if (DateTime.UtcNow - name.At > TimeSpan.FromMinutes(name.Name is null ? 1 : 10))
        {
            name = (await nameOf(o.Validator), DateTime.UtcNow);
            lock (_lock) { if (_names.Count > 1000) _names.Clear(); _names[o.Validator] = name; }
        }
        if (name.Name is null) return false;
        lock (_lock) _offers[o.Validator] = (o, name.Name);
        return true;
    }

    /// <summary>A member of a pool that can be reached here.</summary>
    public void Heard(string tag, string address)
    {
        if (tag.Length != 32 || !PoolService.Acceptable(address, net)) return;
        lock (_lock)
        {
            if (!_hosts.TryGetValue(tag, out var h)) { if (_hosts.Count >= MaxOffers * 2) _hosts.Remove(_hosts.MinBy(x => x.Value.Values.DefaultIfEmpty().Max()).Key); _hosts[tag] = h = []; }
            h[address] = DateTime.UtcNow;
            if (h.Count > MaxHosts) h.Remove(h.MinBy(x => x.Value).Key);
        }
    }
    public string[] HostsOf(string tag) { lock (_lock) return _hosts.TryGetValue(tag, out var h) ? [.. h.Where(x => DateTime.UtcNow - x.Value < TimeSpan.FromHours(1)).OrderByDescending(x => x.Value).Select(x => x.Key)] : []; }

    /// <summary>The answer to a member that asks: all that is open, and where.</summary>
    internal object Answer(JsonElement ask, bool? reached)
    {
        // Only what is newer than what the other one has: an offer is about 8 kB.
        var have = ask.TryGetProperty("have", out var h) && h.ValueKind == JsonValueKind.Object ? h.EnumerateObject().Take(MaxOffers).Where(p => p.Value.ValueKind == JsonValueKind.Number).GroupBy(p => p.Name).ToDictionary(p => p.Key, p => p.First().Value.GetInt64()) : [];
        List<PoolOffer> offers;
        lock (_lock) offers = [.. _offers.Values.Select(o => o.Offer).Where(o => o.Fresh && have.GetValueOrDefault(o.Validator) < o.Time).Take(100)];
        lock (_lock) return new { t = "board", me = _me, serves = Serving, reached, offers, hosts = _offers.Values.Where(o => o.Offer.Fresh).ToDictionary(o => o.Offer.Tag, o => HostsOf(o.Offer.Tag)) };
    }

    /// <summary>What another member sends to ask, taken in. Its own pool is only worth passing on when it can be reached.</summary>
    internal async Task<object> AskedAsync(JsonElement ask, System.Net.IPAddress? from, Func<string, int, Task<bool>> tryReach)
    {
        bool? reached = null;
        var serves = ask.TryGetProperty("serves", out var s) ? s.GetString() ?? "" : "";
        if (from is not null && ask.TryGetProperty("port", out var p) && p.GetInt32() is > 0 and < 65536 and var port && ask.GetProperty("me").GetString() != _me)
        {
            var address = PoolService.Key(from, port);
            reached = await tryReach(from.IsIPv4MappedToIPv6 ? from.MapToIPv4().ToString() : from.ToString(), port);
            if (reached == true) Heard(serves, address);
        }
        if (ask.TryGetProperty("offer", out var o) && o.ValueKind == JsonValueKind.Object && o.Deserialize<PoolOffer>() is { } offer) await TakeAsync(offer);
        return Answer(ask, reached);
    }

    /// <summary>Asks the member at <paramref name="address"/> what it knows. False: no answer, or a member with an older program.</summary>
    /// <param name="serves">The pool that this computer is in, or empty.</param>
    /// <param name="port">Where this computer listens for it, or 0.</param>
    public async Task<bool> AskAsync(string address, Func<CancellationToken, Task<TcpClient>> connect, PoolOffer? own, string serves, int port, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(20_000);
        try
        {
            using var client = await connect(limit.Token);
            var stream = client.GetStream();
            Dictionary<string, long> have;
            lock (_lock) have = _offers.ToDictionary(x => x.Key, x => x.Value.Offer.Time);
            await stream.WriteAsync((byte[])[.. JsonSerializer.SerializeToUtf8Bytes(new { t = "board", net = net.Hrp, me = _me, serves, port, offer = own, have }), (byte)'\n'], limit.Token);
            var buffer = new byte[1 << 16];
            var line = new MemoryStream();
            for (int read = 0; read < 4 << 20;)
            {
                int n = await stream.ReadAsync(buffer, limit.Token);
                if (n == 0) return false;
                read += n;
                int start = 0;
                for (int i = 0; i < n; i++)
                {
                    if (buffer[i] != '\n') continue;
                    line.Write(buffer, start, i - start);
                    start = i + 1;
                    using var doc = JsonDocument.Parse(line.ToArray());
                    line.SetLength(0);
                    var m = doc.RootElement;
                    // Every member greets first.
                    if (m.GetProperty("t").GetString() != "board") continue;
                    if (m.GetProperty("me").GetString() == _me) return false;
                    if (m.TryGetProperty("reached", out var r) && r.ValueKind is JsonValueKind.True or JsonValueKind.False) Reachable = r.GetBoolean();
                    if (m.TryGetProperty("serves", out var its)) Heard(its.GetString() ?? "", address);
                    foreach (var o in m.GetProperty("offers").EnumerateArray().Take(100)) if (o.Deserialize<PoolOffer>() is { } offer) await TakeAsync(offer);
                    foreach (var h in m.GetProperty("hosts").EnumerateObject().Take(MaxOffers)) foreach (var a in h.Value.EnumerateArray().Take(MaxHosts)) Heard(h.Name, a.GetString() ?? "");
                    return true;
                }
                line.Write(buffer, start, n - start);
            }
            return false;
        }
        catch (Exception e) when (e is IOException or SocketException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or HttpRequestException or RpcException || e is OperationCanceledException && !stop.IsCancellationRequested) { return false; }
    }

    /// <summary>Somebody connected here: that shows it too. Not from the same home, which says nothing about the internet.</summary>
    internal void Reached(System.Net.IPAddress from) { if (net.Practice || PoolService.Acceptable(PoolService.Key(from, 1), Network.Main)) Reachable = true; }

    /// <summary>It is not open to others any more, or not in the same way.</summary>
    public void ForgetReach() => Reachable = null;
}

/// <summary>A pool in the list of the page Mine pool.</summary>
public sealed record PoolRow(string Title, string Detail, string Button, bool On, PoolOffer Offer);

/// <summary>The words that both windows show about pools.</summary>
public static class PoolLook
{
    public static string NameOr(string name, string validator) => name.Length > 0 ? name : $"Validator {validator[..8]}";
    private static string Hashes(double h) => h >= 1e6 ? $"{h / 1e6:0.0} MH/s" : h >= 1e4 ? $"{h / 1e3:0.0} kH/s" : $"{h:N0} H/s";
    private static string Members(int n) => $"{n:N0} member{(n == 1 ? "" : "s")}";

    public const string NoPools = "No validator has a public pool now. The list renews by itself.";
    public static List<PoolRow> Rows(MiningService m)
    {
        var joined = m.Data.Pool;
        var own = m.OwnPool()?.Id;
        List<PoolRow> list = [];
        var open = m.Board.Open;
        // The pool that this computer is in stays in the list, also when nothing is heard of it.
        if (joined is not null && !open.Any(o => o.Offer.Tag == joined.Tag))
            list.Add(new(NameOr(m.Data.PoolName, joined.Validator), open.Any(o => o.Offer.Validator == joined.Validator) ? $"Fee {joined.Fee}%. This validator has a new fee: join again below" : $"Fee {joined.Fee}%. Not open now, choose another pool", "Joined", true, joined));
        list.AddRange(open.Select(o => new PoolRow(o.Name, $"{(o.Offer.Validator == own ? "Your own" : "Validator")} pool, fee {o.Offer.Fee}%, {Members(o.Offer.Members)}, {Hashes(o.Offer.Speed)}", o.Offer.Tag == joined?.Tag ? "Joined" : "Join", o.Offer.Tag == joined?.Tag, o.Offer)));
        return list;
    }

    public static string PoolHint(MiningService m) => m.Data.Pool is { } p
        ? $"Pool of {NameOr(m.Data.PoolName, p.Validator)}, fee {p.Fee}%. Rewards go straight from each block to every member."
        : "Join the pool of a validator. Rewards go straight from each block to every member.";

    /// <summary>How the validator's own pool stands: a line about its members, a word, and whether it is open.</summary>
    public static (string Members, string State, bool Open) Own(MiningService m)
    {
        if (m.OwnPool() is null) return ("It opens when your GEM are locked", "Closed", false);
        if (!m.OwnRuns) return (m.Wanted ? "It opens when mining goes on here" : "It opens when you start mining here", "Closed", false);
        var who = $"{Members(m.MembersNow)}, {Hashes(m.View?.Speed ?? 0)} together";
        if (m.Tor) return ("Turn Tor off, or nobody can connect to this PC", "Tor is on", false);
        return m.Board.Reachable switch
        {
            true => (who, "Open", true),
            false => ($"Others cannot connect to {m.Place}. Open port {m.PoolPortNow} in {(m.Remote ? "its firewall, at your VPS provider too" : "your router and firewall")}", "Not reachable", false),
            _ => (who, "Checking", false),
        };
    }
}
