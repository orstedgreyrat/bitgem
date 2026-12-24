// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bitgem.Wallet;

/// <summary>What the small networks of Tron and Solana have in common.</summary>
abstract class MockServer(int port, bool mines)
{
    public bool Down, Forgets, BreakAfterSend;
    public int Asked;
    protected readonly object Lock = new();
    public string Url => $"http://localhost:{port}";

    public abstract void Mine();
    /// <summary>Called for one question at a time.</summary>
    protected abstract JsonNode Answer(string path, JsonElement body);
    protected abstract void Fund(string token, string address, long value);
    protected abstract bool IsSend(string path, JsonElement body);

    public async Task RunAsync()
    {
        using var l = new HttpListener();
        l.Prefixes.Add(Url + "/");
        l.Start();
        if (mines) _ = Task.Run(async () => { while (true) { await Task.Delay(1000); Mine(); } });
        while (true)
        {
            var x = await l.GetContextAsync();
            _ = Task.Run(() =>
            {
                try
                {
                    using var reader = new StreamReader(x.Request.InputStream);
                    var text = reader.ReadToEnd();
                    var path = x.Request.Url!.AbsolutePath;
                    Interlocked.Increment(ref Asked);
                    if (Down) { x.Response.StatusCode = 503; x.Response.Close(); return; }
                    var p = path.Trim('/').Split('/');
                    if (p[0] == "mock") { lock (Lock) Fund(p[2] == "-" ? "" : p[2], p[3], long.Parse(p[4])); x.Response.Close("ok"u8.ToArray(), false); return; }
                    using var body = JsonDocument.Parse(text);
                    string answer;
                    lock (Lock) answer = Answer(path, body.RootElement).ToJsonString();
                    if (BreakAfterSend && IsSend(path, body.RootElement)) { BreakAfterSend = false; x.Response.Abort(); return; }
                    x.Response.Close(Encoding.UTF8.GetBytes(answer), false);
                }
                catch (Exception e) { Console.WriteLine("mock: " + e); x.Response.Abort(); }
            });
        }
    }

    public void Give(string token, string address, long value) { lock (Lock) Fund(token, address, value); }
}

/// <summary>A small Tron network in memory. It reads real signed payments, finds the sender from the signature and moves balances.</summary>
sealed class MockTron(int port, bool mines) : MockServer(port, mines)
{
    public sealed record Tx(string Id, byte[] Owner, byte[] To, long Value, byte[] Data, long FeeLimit, long Expiration, int Size);

    public long Head = 5000, Skew;
    public readonly Dictionary<string, long> Coins = [], Tokens = [], Used = [];
    public readonly List<Tx> Pool = [];
    public readonly Dictionary<string, JsonObject> Infos = [];
    public long EnergyPrice = 100;
    public bool Revert;
    private const string Odd = "TLyqzVGLV1srkB7dToTAEqgDSfPtXRJZYH"; // a token that the wallet does not know
    private long Time => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Skew;
    private static string IdOf(long n) => n == 0 ? TronNetwork.Current.Genesis : n.ToString("x16") + Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(n)))[..48];

    protected override void Fund(string token, string address, long value)
    {
        if (token.Length == 0) Coins[address] = Coins.GetValueOrDefault(address) + value;
        else Tokens[token + address] = Tokens.GetValueOrDefault(token + address) + value;
    }
    protected override bool IsSend(string path, JsonElement body) => path.EndsWith("broadcasthex");

    public override void Mine() { lock (Lock) { Head++; foreach (var t in Pool.ToList()) { Pool.Remove(t); if (t.Expiration > Time) Run(t); } } }
    public void Mine(int blocks) { for (int i = 0; i < blocks; i++) Mine(); }

    private static string Name(byte[] b21) => TronAddress.FromBytes(b21);
    private long Energy(string token, string to) => Tokens.GetValueOrDefault(token + to) > 0 ? 29650 : 64650;

    private void Run(Tx t)
    {
        var (owner, to) = (Name(t.Owner), Name(t.To));
        long fee = 0;
        var info = new JsonObject { ["id"] = t.Id, ["blockNumber"] = Head, ["receipt"] = new JsonObject() };
        if (t.Data.Length == 0 && !Coins.ContainsKey(to)) fee = 1_100_000;
        else if (Used.GetValueOrDefault(owner) + t.Size <= 600) Used[owner] = Used.GetValueOrDefault(owner) + t.Size;
        else fee = t.Size * 1000;
        if (t.Data.Length == 0) { Coins[owner] -= t.Value; Coins[to] = Coins.GetValueOrDefault(to) + t.Value; }
        else
        {
            var receiver = Name([0x41, .. t.Data[16..36]]);
            var value = (long)new BigInteger(t.Data.AsSpan(36, 32), true, true);
            var energy = Energy(to, receiver);
            var ok = !Revert && energy * EnergyPrice <= t.FeeLimit && Tokens.GetValueOrDefault(to + owner) >= value;
            fee += Math.Min(energy * EnergyPrice, t.FeeLimit);
            if (ok) { Tokens[to + owner] -= value; Tokens[to + receiver] = Tokens.GetValueOrDefault(to + receiver) + value; }
            else info["result"] = "FAILED";
            info["receipt"]!["result"] = ok ? "SUCCESS" : "REVERT";
        }
        Coins[owner] -= fee;
        if (Coins[owner] < 0) throw new Exception("negative balance");
        if (fee > 0) info["fee"] = fee;
        Infos[t.Id] = info;
    }

    private static JsonObject Refuse(string code, string text) => new() { ["result"] = false, ["code"] = code, ["message"] = Convert.ToHexStringLower(Encoding.ASCII.GetBytes(text)) };

    protected override JsonNode Answer(string path, JsonElement b)
    {
        string S(string name) => b.TryGetProperty(name, out var v) ? v.GetString()! : "";
        switch (path)
        {
            case "/wallet/getblock":
                var n = S("id_or_num") == "0" ? 0 : Head;
                return new JsonObject { ["blockID"] = IdOf(n), ["block_header"] = new JsonObject { ["raw_data"] = n == 0 ? new JsonObject() : new JsonObject { ["number"] = n, ["timestamp"] = Time } } };
            case "/wallet/getaccount":
                if (S("address") is TokenA or Odd) return new JsonObject { ["address"] = S("address"), ["type"] = "Contract" };
                return !Coins.TryGetValue(S("address"), out var c) ? new JsonObject() : c == 0 ? new JsonObject { ["address"] = S("address") } : new JsonObject { ["address"] = S("address"), ["balance"] = c };
            case "/wallet/getaccountresource": return new JsonObject { ["freeNetLimit"] = 600, ["freeNetUsed"] = Used.GetValueOrDefault(S("address")) };
            case "/wallet/getchainparameters":
                return new JsonObject { ["chainParameter"] = new JsonArray(new[] { ("getTransactionFee", 1000L), ("getEnergyFee", EnergyPrice), ("getCreateNewAccountFeeInSystemContract", 1_000_000), ("getCreateAccountFee", 100_000) }.Select(p => (JsonNode)new JsonObject { ["key"] = p.Item1, ["value"] = p.Item2 }).Append(new JsonObject { ["key"] = "getNothing" }).ToArray()) };
            case "/wallet/gettransactioninfobyid": return Infos.TryGetValue(S("value"), out var info) ? info.DeepClone() : new JsonObject();
            case "/wallet/triggerconstantcontract": return Call(S("contract_address"), S("owner_address"), S("function_selector"), Convert.FromHexString(S("parameter")));
            case "/wallet/broadcasthex": return Take(Convert.FromHexString(S("transaction")));
        }
        throw new Exception(path);
    }

    public const string TokenA = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";

    private JsonObject Call(string contract, string owner, string function, byte[] args)
    {
        static byte[] Text(string s) => [.. EvmTransaction.Word(32), .. EvmTransaction.Word(s.Length), .. Encoding.ASCII.GetBytes(s), .. new byte[32 - s.Length % 32]];
        byte[]? answer = function switch
        {
            "balanceOf(address)" => EvmTransaction.Word(Tokens.GetValueOrDefault(contract + Name([0x41, .. args[12..32]]))),
            "transfer(address,uint256)" => !Revert && Tokens.GetValueOrDefault(contract + owner) >= new BigInteger(args.AsSpan(32, 32), true, true) ? new byte[32] : null,
            "symbol()" when contract == Odd => Text("ODD"),
            "name()" when contract == Odd => Text("Odd <b>token\n</b> with a very long name"),
            "decimals()" when contract == Odd => EvmTransaction.Word(3),
            _ => null,
        };
        if (answer is null) return new() { ["result"] = new JsonObject { ["result"] = true, ["message"] = Convert.ToHexStringLower("REVERT opcode executed"u8) } };
        return new() { ["result"] = new JsonObject { ["result"] = true }, ["energy_used"] = function.StartsWith("transfer") ? Energy(contract, Name([0x41, .. args[12..32]])) : 500, ["constant_result"] = new JsonArray(Convert.ToHexStringLower(answer)) };
    }

    // ---- a reader of its own, so that a mistake in the writer cannot hide

    private static List<(int Field, long Number, byte[] Bytes)> Fields(byte[] b)
    {
        var list = new List<(int, long, byte[])>();
        int at = 0;
        long Next() { long v = 0; for (int s = 0; ; s += 7) { var x = b[at++]; v |= (long)(x & 127) << s; if (x < 128) return v; } }
        while (at < b.Length)
        {
            var tag = Next();
            if ((tag & 7) == 0) { list.Add(((int)(tag >> 3), Next(), [])); continue; }
            if ((tag & 7) != 2) throw new InvalidDataException("wire type");
            var size = (int)Next();
            list.Add(((int)(tag >> 3), 0, b[at..(at + size)]));
            at += size;
        }
        return list;
    }

    private JsonObject Take(byte[] all)
    {
        var tx = Fields(all);
        var raw = tx.Single(f => f.Field == 1).Bytes;
        var sig = tx.Single(f => f.Field == 2).Bytes;
        var r = Fields(raw);
        long Num(int f) => r.Where(x => x.Field == f).Select(x => x.Number).SingleOrDefault();
        byte[] Get(List<(int Field, long Number, byte[] Bytes)> l, int f) => l.Where(x => x.Field == f).Select(x => x.Bytes).SingleOrDefault() ?? [];
        var id = Convert.ToHexStringLower(SHA256.HashData(raw));
        if (Infos.ContainsKey(id) || Pool.Any(t => t.Id == id)) return Refuse("DUP_TRANSACTION_ERROR", "Dup transaction.");
        var known = Enumerable.Range(0, 100).Select(i => Convert.FromHexString(IdOf(Head - i))).Any(h => h.AsSpan(6, 2).SequenceEqual(Get(r, 1)) && h.AsSpan(8, 8).SequenceEqual(Get(r, 4)));
        if (!known) return Refuse("TAPOS_ERROR", "Tapos check error.");
        if (Num(8) <= Time || Num(8) > Time + 86_400_000) return Refuse("TRANSACTION_EXPIRATION_ERROR", "Transaction expired");
        var contract = Fields(Get(r, 11));
        var kind = contract.Single(f => f.Field == 1).Number;
        var any = Fields(Get(contract, 2));
        if (Encoding.ASCII.GetString(Get(any, 1)) != "type.googleapis.com/protocol." + (kind == 1 ? "TransferContract" : kind == 31 ? "TriggerSmartContract" : "?")) return Refuse("CONTRACT_VALIDATE_ERROR", "type");
        var c = Fields(Get(any, 2));
        var (owner, to, value) = (Get(c, 1), Get(c, 2), c.Where(f => f.Field == 3).Select(f => f.Number).SingleOrDefault());
        if (sig.Length != 65 || sig[64] is not (27 or 28) || !Secp256k1.Keccak(Secp256k1.Recover([.. sig[..64], (byte)(sig[64] - 27)], SHA256.HashData(raw)).AsSpan(1))[12..].AsSpan().SequenceEqual(owner.AsSpan(1))) return Refuse("SIGERROR", "Validate signature error");
        var from = Name(owner);
        if (!Coins.TryGetValue(from, out var have)) return Refuse("CONTRACT_VALIDATE_ERROR", $"Contract validate error : account [{from}] does not exist");
        if (kind == 1 && (value <= 0 || have < value + (Coins.ContainsKey(Name(to)) ? 0 : 1_100_000))) return Refuse("CONTRACT_VALIDATE_ERROR", "Contract validate error : Validate TransferContract error, balance is not sufficient.");
        var data = kind == 31 ? Get(c, 4) : [];
        if (kind == 31 && (data.Length != 68 || !data.AsSpan(0, 4).SequenceEqual(Convert.FromHexString("a9059cbb")))) return Refuse("CONTRACT_VALIDATE_ERROR", "unknown call");
        if (!Forgets) Pool.Add(new(id, owner, to, value, data, Num(18), Num(8), all.Length + 64));
        return new() { ["result"] = true, ["txid"] = id };
    }
}
