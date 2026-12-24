// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Bitgem.Wallet;

/// <summary>
/// Four small Ethereum type networks in memory. They read real signed transactions, find the sender from the
/// signature and move balances, so a mistake in signing or in the amounts shows up. http://localhost:port/eth and so on.
/// </summary>
sealed class MockEvm(int port, bool mines)
{
    public sealed class Chain(EvmNetwork net)
    {
        public readonly EvmNetwork Net = net;
        /// <summary>One per block: "contract|address" and "nonce|address".</summary>
        public readonly List<Dictionary<string, BigInteger>> States = [new()];
        public readonly List<Tx> Pool = [];
        public readonly Dictionary<string, JsonObject> Receipts = [];
        public bool Down, Forgets, BreakAfterSend;
        public BigInteger BaseFee = 30_000_000_000;
        public BigInteger Get(string key, int block) => States[Math.Clamp(block, 0, States.Count - 1)].GetValueOrDefault(key.ToLowerInvariant());
    }
    public sealed record Tx(string Hash, string From, ulong Nonce, BigInteger Tip, BigInteger Max, ulong Gas, string To, BigInteger Value, byte[] Data);

    public readonly Dictionary<string, Chain> Chains = EvmNetwork.All.ToDictionary(n => n.Id, n => new Chain(n));
    public string Url(EvmNetwork n) => $"http://localhost:{port}/{n.Id}";
    private const string Odd = "0x00000000000000000000000000000000000000aa"; // a token that the wallet does not know

    public void Fund(string net, string contract, string address, BigInteger v)
    {
        var c = Chains[net];
        var k = $"{contract}|{address}".ToLowerInvariant();
        lock (c) c.States.Add(new(c.States[^1]) { [k] = c.Get(k, int.MaxValue) + v });
    }

    public void Mine(string net, int blocks = 1) { var c = Chains[net]; lock (c) for (int i = 0; i < blocks; i++) MineOne(c); }

    private static void MineOne(Chain c)
    {
        var s = new Dictionary<string, BigInteger>(c.States[^1]);
        void Add(string coin, string a, BigInteger v) { var k = $"{coin}|{a}".ToLowerInvariant(); s[k] = s.GetValueOrDefault(k) + v; if (s[k].Sign < 0) throw new Exception("negative balance"); }
        foreach (var t in c.Pool.OrderBy(t => t.Nonce).ToList())
        {
            if (s.GetValueOrDefault($"nonce|{t.From}".ToLowerInvariant()) != t.Nonce) continue;
            c.Pool.Remove(t);
            var used = t.Data.Length > 0 ? 45000 : 21000;
            var price = c.BaseFee + t.Tip;
            var l1 = c.Net.HasL1Fee ? 1234567 : 0;
            var ok = true;
            Add("", t.From, -(used * price + l1));
            if (t.Data.Length == 0) { Add("", t.From, -t.Value); Add("", t.To, t.Value); }
            else
            {
                var (to, v) = ("0x" + Convert.ToHexStringLower(t.Data[16..36]), new BigInteger(t.Data.AsSpan(36, 32), true, true));
                ok = s.GetValueOrDefault($"{t.To}|{t.From}".ToLowerInvariant()) >= v;
                if (ok) { Add(t.To, t.From, -v); Add(t.To, to, v); }
            }
            Add("nonce", t.From, 1);
            c.Receipts[t.Hash] = new() { ["blockNumber"] = Hex(c.States.Count), ["status"] = ok ? "0x1" : "0x0", ["gasUsed"] = Hex(used), ["effectiveGasPrice"] = Hex(price), ["l1Fee"] = Hex(l1) };
        }
        c.States.Add(s);
    }

    private static string Hex(BigInteger v) => "0x" + (v.IsZero ? "0" : v.ToString("x").TrimStart('0'));
    private static string Word(BigInteger v) => "0x" + Convert.ToHexStringLower(EvmTransaction.Word(v));
    private static string Str(string t) { var b = Encoding.UTF8.GetBytes(t); return "0x" + Convert.ToHexStringLower([.. EvmTransaction.Word(32), .. EvmTransaction.Word(b.Length), .. b, .. new byte[(32 - b.Length % 32) % 32]]); }

    public async Task RunAsync()
    {
        using var l = new HttpListener();
        l.Prefixes.Add($"http://localhost:{port}/");
        l.Start();
        if (mines) _ = Task.Run(async () => { while (true) { await Task.Delay(1000); foreach (var c in Chains.Keys) Mine(c); } });
        while (true)
        {
            var x = await l.GetContextAsync();
            _ = Task.Run(() =>
            {
                try
                {
                    using var body = new StreamReader(x.Request.InputStream);
                    var q = JsonNode.Parse(body.ReadToEnd())!;
                    var c = Chains[x.Request.Url!.AbsolutePath.Trim('/')];
                    var method = (string)q["method"]!;
                    if (c.Down) { x.Response.StatusCode = 503; x.Response.Close(Encoding.UTF8.GetBytes("<html>down</html>"), false); return; }
                    var answer = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = q["id"]!.DeepClone() };
                    try { lock (c) answer["result"] = Answer(c, method, q["params"]!.AsArray()); }
                    catch (InvalidDataException e) { answer["error"] = new JsonObject { ["code"] = -32000, ["message"] = e.Message }; }
                    if (c.BreakAfterSend && method == "eth_sendRawTransaction") { c.BreakAfterSend = false; x.Response.Abort(); return; }
                    x.Response.Close(Encoding.UTF8.GetBytes(answer.ToJsonString()), false);
                }
                catch (Exception e) { Console.WriteLine("mock: " + e); x.Response.Abort(); }
            });
        }
    }

    private JsonNode? Answer(Chain c, string method, JsonArray p)
    {
        int Block(string? tag) => tag is null or "latest" or "pending" ? c.States.Count - 1 : int.Parse(tag[2..], NumberStyles.HexNumber);
        string S(int i) => (string)p[i]!;
        switch (method)
        {
            case "eth_chainId": return Hex(c.Net.ChainId);
            case "eth_blockNumber": return Hex(c.States.Count - 1);
            case "eth_getBalance": return Hex(c.Get("|" + S(0), Block(S(1))));
            case "eth_getTransactionCount": return Hex(c.Get("nonce|" + S(0), Block(S(1))) + (S(1) == "pending" ? c.Pool.Count(t => t.From.Equals(S(0), StringComparison.OrdinalIgnoreCase)) : 0));
            case "eth_maxPriorityFeePerGas": return Hex(1_000_000_000);
            case "eth_getBlockByNumber": return new JsonObject { ["number"] = Hex(c.States.Count - 1), ["baseFeePerGas"] = Hex(c.BaseFee) };
            case "eth_estimateGas": return Hex((string)p[0]!["data"]! == "0x" ? 21000 : 45000);
            case "eth_getTransactionReceipt": return c.Receipts.GetValueOrDefault(S(0))?.DeepClone();
            case "eth_call":
                var (to, data) = ((string)p[0]!["to"]!, (string)p[0]!["data"]!);
                if (to.StartsWith("0x4200")) return Word(1000);
                if (data.StartsWith("0x70a08231")) return Word(c.Get($"{to}|0x{data[34..]}", Block(S(1))));
                if (!to.Equals(Odd, StringComparison.OrdinalIgnoreCase)) return "0x";
                return data switch { "0x95d89b41" => Str("ODD\u0007\u202e"), "0x06fdde03" => Str("Odd test token with a very long name"), "0x313ce567" => Word(3), _ => "0x" };
            case "eth_sendRawTransaction":
                var t = Read(c, Convert.FromHexString(S(0)[2..]));
                if (c.Forgets) return t.Hash;
                if (c.Pool.Any(o => o.Hash == t.Hash)) throw new InvalidDataException("already known");
                if (t.Nonce < c.Get("nonce|" + t.From, int.MaxValue)) throw new InvalidDataException("nonce too low");
                if (t.Gas * t.Max + t.Value > c.Get("|" + t.From, int.MaxValue)) throw new InvalidDataException("insufficient funds for gas * price + value");
                if (t.Max < c.BaseFee + t.Tip) throw new InvalidDataException("max fee per gas less than block base fee");
                c.Pool.Add(t);
                return t.Hash;
            case "mock_fund": Fund(c.Net.Id, S(0), S(1), BigInteger.Parse(S(2))); return true;
            default: throw new InvalidDataException("the method does not exist");
        }
    }

    // A reader of its own, so that a mistake in the writer cannot hide.
    private static Tx Read(Chain c, byte[] raw)
    {
        if (raw[0] != 2) throw new InvalidDataException("transaction type not supported");
        int at = 1;
        var f = List(raw, ref at);
        if (at != raw.Length || f.Count != 12) throw new InvalidDataException("rlp: wrong size");
        BigInteger N(int i) { var b = (byte[])f[i]; return b.Length > 0 && b[0] == 0 ? throw new InvalidDataException("rlp: leading zero") : new BigInteger(b, true, true); }
        if (N(0) != c.Net.ChainId) throw new InvalidDataException("invalid chain id for signer");
        if (((List<object>)f[8]).Count != 0) throw new InvalidDataException("access list");
        // The signed part is the same list without its last three items.
        int inner = 1;
        Head(raw, ref inner);
        int cut = inner;
        for (int i = 0; i < 9; i++) Item(raw, ref cut);
        var body = raw[inner..cut];
        byte[] head = body.Length < 56 ? [(byte)(0xc0 + body.Length)] : body.Length < 256 ? [0xf8, (byte)body.Length] : [0xf9, (byte)(body.Length >> 8), (byte)body.Length];
        byte[] sig = [.. EvmTransaction.Word(N(10)), .. EvmTransaction.Word(N(11)), (byte)N(9)];
        var from = EvmAddress.FromPublic(Secp256k1.Recover(sig, Secp256k1.Keccak([2, .. head, .. body])));
        return new("0x" + Convert.ToHexStringLower(Secp256k1.Keccak(raw)), from, (ulong)N(1), N(2), N(3), (ulong)N(4), "0x" + Convert.ToHexStringLower((byte[])f[5]), N(6), (byte[])f[7]);
    }

    private static (int Length, bool IsList) Head(byte[] b, ref int at)
    {
        int h = b[at];
        if (h < 0x80) return (1, false);
        at++;
        var list = h >= 0xc0;
        int n = h - (list ? 0xc0 : 0x80);
        if (n < 56) return (n, list);
        int length = 0;
        for (int i = 0; i < n - 55; i++) length = length << 8 | b[at++];
        return (length, list);
    }

    private static object Item(byte[] b, ref int at)
    {
        int s = at;
        var (n, list) = Head(b, ref at);
        if (list) { at = s; return List(b, ref at); }
        at += n;
        return b[(at - n)..at];
    }

    private static List<object> List(byte[] b, ref int at)
    {
        var (n, _) = Head(b, ref at);
        var end = at + n;
        var r = new List<object>();
        while (at < end) r.Add(Item(b, ref at));
        return r;
    }
}
