// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Bitgem.Wallet;

/// <summary>A small Bitcoin network in memory with the Esplora interface. It reads real signed payments and checks every signature.</summary>
sealed class MockBtc(int port, bool mines)
{
    public sealed record Coin(string Tx, uint Vout, long Value, string Address);
    public sealed class Tx { public string Id = ""; public long Height; public long Time; public long Fee; public bool Mined; public List<Coin> In = [], Out = []; public int Size; }

    public readonly List<Tx> All = [];
    public long Tip = 1000;
    public bool Down, Forgets, BreakAfterSend, Holds, Replaces = true;
    public double Rate = 2;
    public int Asked;
    private readonly object _lock = new();
    public string Url => $"http://localhost:{port}";

    public string Fund(string address, long value, bool mined = false)
    {
        lock (_lock)
        {
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            All.Add(new() { Id = id, Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Fee = 200, Mined = mined, In = mined ? [] : [new(new string('1', 64), 0, value + 200, "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4")], Out = [new(id, 0, 5000, "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4"), new(id, 1, value, address)] });
            return id;
        }
    }

    public void Drop(string id) { lock (_lock) All.RemoveAll(t => t.Id == id); }

    public void Mine(int blocks = 1)
    {
        lock (_lock)
        {
            Tip++;
            foreach (var t in All.Where(t => t.Height == 0)) t.Height = Tip;
            Tip += blocks - 1;
        }
    }

    public async Task RunAsync()
    {
        using var l = new HttpListener();
        l.Prefixes.Add(Url + "/");
        l.Start();
        if (mines) _ = Task.Run(async () => { while (true) { await Task.Delay(3000); if (!Holds) Mine(); } });
        while (true)
        {
            var x = await l.GetContextAsync();
            _ = Task.Run(() =>
            {
                try
                {
                    using var body = new StreamReader(x.Request.InputStream);
                    var text = body.ReadToEnd();
                    Interlocked.Increment(ref Asked);
                    if (Down) { x.Response.StatusCode = 503; x.Response.Close(); return; }
                    string answer;
                    try { lock (_lock) answer = Answer(x.Request.Url!.AbsolutePath, text); }
                    catch (InvalidDataException e) { x.Response.StatusCode = 400; answer = "sendrawtransaction RPC error: " + e.Message; }
                    if (BreakAfterSend && x.Request.HttpMethod == "POST") { BreakAfterSend = false; x.Response.Abort(); return; }
                    x.Response.Close(Encoding.UTF8.GetBytes(answer), false);
                }
                catch (Exception e) { Console.WriteLine("mock: " + e); x.Response.Abort(); }
            });
        }
    }

    private string Answer(string path, string body)
    {
        var p = path.Trim('/').Split('/');
        switch (p[0])
        {
            case "block-height": return BtcNetwork.Current.Genesis;
            case "blocks": return Tip.ToString();
            case "fee-estimates": return $"{{\"2\":9.5,\"3\":{Rate.ToString(CultureInfo.InvariantCulture)},\"6\":1.0}}";
            case "tx": return Take(Convert.FromHexString(body));
            case "mock" when p[1] == "hold": Holds = p[2] == "1"; return "ok";
            case "mock": return Fund(p[2], long.Parse(p[3]));
        }
        var mine = All.Where(t => t.In.Concat(t.Out).Any(c => c.Address == p[1])).ToList();
        var done = mine.Where(t => t.Height > 0).OrderByDescending(t => t.Height).ThenBy(t => t.Id).ToList();
        if (p.Length == 2) return new JsonObject { ["address"] = p[1], ["chain_stats"] = new JsonObject { ["tx_count"] = done.Count }, ["mempool_stats"] = new JsonObject { ["tx_count"] = mine.Count - done.Count } }.ToJsonString();
        if (p.Length == 5) return Json(done.Skip(done.FindIndex(t => t.Id == p[4]) + 1).Take(25));
        return Json(mine.Where(t => t.Height == 0).Concat(done.Take(25)));
    }

    private static string Json(IEnumerable<Tx> list) => new JsonArray([.. list.Select(t => (JsonNode)new JsonObject
    {
        ["txid"] = t.Id, ["fee"] = t.Fee,
        ["vin"] = new JsonArray(t.Mined ? [new JsonObject { ["txid"] = new string('0', 64), ["vout"] = 0xffffffff, ["prevout"] = null, ["is_coinbase"] = true }]
            : [.. t.In.Select(c => (JsonNode)new JsonObject { ["txid"] = c.Tx, ["vout"] = c.Vout, ["is_coinbase"] = false, ["prevout"] = new JsonObject { ["scriptpubkey_address"] = c.Address, ["value"] = c.Value } })]),
        ["vout"] = new JsonArray([.. t.Out.Select(c => (JsonNode)new JsonObject { ["scriptpubkey_address"] = c.Address, ["value"] = c.Value })]),
        ["status"] = t.Height > 0 ? new JsonObject { ["confirmed"] = true, ["block_height"] = t.Height, ["block_time"] = t.Time } : new JsonObject { ["confirmed"] = false },
    })]).ToJsonString();

    // ---- a reader of its own, so that a mistake in the writer cannot hide

    private static byte[] Twice(byte[] b) => SHA256.HashData(SHA256.HashData(b));

    private string Take(byte[] raw)
    {
        int at = 0;
        byte[] Get(int n) { var r = raw[at..(at + n)]; at += n; return r; }
        uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Get(4));
        int Count() { int c = Get(1)[0]; return c < 253 ? c : BinaryPrimitives.ReadUInt16LittleEndian(Get(2)); }
        var version = Get(4);
        if (raw[4] != 0 || raw[5] != 1) throw new InvalidDataException("{\"code\":-22,\"message\":\"TX decode failed\"}");
        at = 6;
        var inputs = new List<(byte[] Point, byte[] Sequence)>();
        for (int n = Count(); n > 0; n--) { var point = Get(36); if (Count() != 0) throw new InvalidDataException("script-sig must be empty"); inputs.Add((point, Get(4))); }
        var from = at;
        var outputs = new List<(long Value, byte[] Script)>();
        for (int n = Count(); n > 0; n--) { var v = BinaryPrimitives.ReadInt64LittleEndian(Get(8)); outputs.Add((v, Get(Count()))); }
        var body = raw[6..at];
        var witness = inputs.Select(_ => { if (Count() != 2) throw new InvalidDataException("bad-witness"); return (Sig: Get(Count()), Pub: Get(Count())); }).ToList();
        var lockTime = Get(4);
        if (at != raw.Length) throw new InvalidDataException("TX decode failed");
        var idBytes = Twice([.. version, .. body, .. lockTime]);
        var id = Convert.ToHexStringLower([.. idBytes.Reverse()]);
        if (All.Any(t => t.Id == id)) throw new InvalidDataException("{\"code\":-27,\"message\":\"Transaction already in block chain\"}");
        var tx = new Tx { Id = id, Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        var conflicts = new List<Tx>();
        var listed = outputs.SelectMany(o => (byte[])[.. BitConverter.GetBytes(o.Value), (byte)o.Script.Length, .. o.Script]).ToArray();
        for (int n = 0; n < inputs.Count; n++)
        {
            var (point, sequence) = inputs[n];
            var (prev, vout) = (Convert.ToHexStringLower([.. point[..32].Reverse()]), BinaryPrimitives.ReadUInt32LittleEndian(point.AsSpan(32)));
            var coin = All.SelectMany(t => t.Out).FirstOrDefault(c => c.Tx == prev && c.Vout == vout) ?? throw new InvalidDataException("{\"code\":-25,\"message\":\"bad-txns-inputs-missingorspent\"}");
            // Replace by fee, as the network: only a payment that waits, and only for a higher fee.
            foreach (var other in All.Where(t => t.In.Any(c => c.Tx == prev && c.Vout == vout)).ToList())
                if (other.Height > 0 || !Replaces) throw new InvalidDataException("{\"code\":-26,\"message\":\"txn-mempool-conflict\"}");
                else conflicts.Add(other);
            var (sig, pub) = witness[n];
            var hash160 = BtcAddress.Hash160(pub);
            if (Bech32m.EncodeSegwit("bc", 0, hash160) != coin.Address) throw new InvalidDataException("mandatory-script-verify-flag-failed (wrong key)");
            byte[] message = [.. version, .. Twice([.. inputs.SelectMany(i => i.Point)]), .. Twice([.. inputs.SelectMany(i => i.Sequence)]), .. point, 0x19, 0x76, 0xa9, 20, .. hash160, 0x88, 0xac, .. BitConverter.GetBytes(coin.Value), .. sequence, .. Twice(listed), .. lockTime, 1, 0, 0, 0];
            if (!Signed(sig, Twice(message), pub)) throw new InvalidDataException("mandatory-script-verify-flag-failed (Signature must be zero for failed CHECK(MULTI)SIG operation)");
            tx.In.Add(coin);
        }
        uint k = 0;
        foreach (var o in outputs) tx.Out.Add(new(id, k++, o.Value, Address(o.Script)));
        tx.Fee = tx.In.Sum(c => c.Value) - tx.Out.Sum(c => c.Value);
        tx.Size = ((8 + body.Length) * 3 + raw.Length + 3) / 4;
        if (tx.Fee < tx.Size) throw new InvalidDataException("{\"code\":-26,\"message\":\"min relay fee not met\"}");
        if (conflicts.Any(o => tx.Fee < o.Fee + tx.Size)) throw new InvalidDataException("{\"code\":-26,\"message\":\"insufficient fee, rejecting replacement\"}");
        foreach (var o in conflicts) All.Remove(o);
        if (outputs.Any(o => o.Value < 294)) throw new InvalidDataException("dust");
        if (!Forgets) All.Add(tx);
        return id;
    }

    /// <summary>Strict DER, low s, and the key that the signature gives back.</summary>
    public static bool Signed(byte[] sig, byte[] hash, byte[] pub)
    {
        if (sig[^1] != 1 || sig[0] != 0x30 || sig[1] != sig.Length - 3) return false;
        int r = sig[3];
        var (a, b) = (sig[4..(4 + r)], sig[(6 + r)..^1]);
        if (sig[2] != 2 || sig[4 + r] != 2 || sig[5 + r] != b.Length) return false;
        if (new[] { a, b }.Any(n => n[0] >= 0x80 || n.Length > 1 && n[0] == 0 && n[1] < 0x80)) return false;
        static byte[] Wide(byte[] n) { n = [.. n.SkipWhile(x => x == 0)]; return [.. new byte[32 - n.Length], .. n]; }
        for (byte i = 0; i < 2; i++)
            try { if (BtcAddress.Compressed(Secp256k1.Recover([.. Wide(a), .. Wide(b), i], hash)).AsSpan().SequenceEqual(pub)) return true; }
            catch (CryptographicException) { }
        return false;
    }

    private static string Address(byte[] s) =>
        s.Length == 22 && s[0] == 0 ? Bech32m.EncodeSegwit("bc", 0, s.AsSpan(2)) : s.Length == 34 ? Bech32m.EncodeSegwit("bc", s[0] == 0 ? 0 : s[0] - 0x50, s.AsSpan(2)) : s.Length == 25 ? BtcAddress.ToBase58([0x00, .. s[3..23]]) : BtcAddress.ToBase58([0x05, .. s[2..22]]);
}
