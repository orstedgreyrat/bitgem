// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bitgem.Wallet;

/// <summary>A small Solana network in memory. It reads real signed payments, checks the signature and runs the three programs that a wallet needs.</summary>
sealed class MockSol(int port, bool mines) : MockServer(port, mines)
{
    public sealed record Step(string Program, string[] Accounts, byte[] Data);
    public sealed record Tx(string Id, string Payer, Step[] Steps, long Until);
    public sealed class Holder { public string Mint = "", Owner = ""; public ulong Value; }

    public const long Rent = 890_880, TokenRent = 2_039_280;
    public const string Usdc = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", Budget = "ComputeBudget111111111111111111111111111111", System = "11111111111111111111111111111111", Tokens = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA", Opener = "ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL";
    public long Slot = 70_000, Height = 60_000;
    public Dictionary<string, long> Coins = [];
    public readonly Dictionary<string, Holder> Holders = [];
    public readonly List<Tx> Pool = [];
    public readonly Dictionary<string, (long Slot, JsonObject Meta)> Done = [];
    private readonly Dictionary<string, long> _hashes = [];

    protected override void Fund(string token, string address, long value)
    {
        if (token.Length == 0) { Coins[address] = Coins.GetValueOrDefault(address) + value; return; }
        Open(token, address).Value += (ulong)value;
    }
    private Holder Open(string mint, string owner)
    {
        var at = Base58.Encode(SolAddress.TokenAccount(SolAddress.Bytes(owner), SolAddress.Bytes(mint)));
        if (!Holders.TryGetValue(at, out var h)) { Holders[at] = h = new() { Mint = mint, Owner = owner }; Coins[at] = TokenRent; }
        return h;
    }
    protected override bool IsSend(string path, JsonElement body) => body.GetProperty("method").GetString() == "sendTransaction";

    public override void Mine()
    {
        lock (Lock)
        {
            Slot++; Height++;
            foreach (var t in Pool.ToList())
            {
                Pool.Remove(t);
                if (t.Until < Height) continue;
                var before = Coins[t.Payer];
                Coins[t.Payer] -= FeeOf(t.Steps);
                var saved = new Dictionary<string, long>(Coins);
                var error = Run(t);
                if (error is not null) Coins = saved;
                Done[t.Id] = (Slot, new() { ["err"] = error is null ? null : new JsonObject { ["InstructionError"] = error }, ["fee"] = FeeOf(t.Steps), ["preBalances"] = new JsonArray(before, 1), ["postBalances"] = new JsonArray(Coins[t.Payer], 1) });
            }
        }
    }
    public void Mine(int blocks) { for (int i = 0; i < blocks; i++) Mine(); }

    /// <summary>One signature, and what the payment offers for its turn.</summary>
    private static long FeeOf(Step[] steps)
    {
        ulong limit = 200_000, price = 0;
        foreach (var s in steps.Where(s => s.Program == Budget))
            if (s.Data is [2, ..] && s.Data.Length == 5) limit = BinaryPrimitives.ReadUInt32LittleEndian(s.Data.AsSpan(1));
            else if (s.Data is [3, ..] && s.Data.Length == 9) price = BinaryPrimitives.ReadUInt64LittleEndian(s.Data.AsSpan(1));
            else throw new InvalidDataException("invalid budget instruction");
        return 5000 + (long)((limit * price + 999_999) / 1_000_000);
    }

    /// <summary>What is wrong, or null.</summary>
    private string? Run(Tx t)
    {
        foreach (var s in t.Steps)
        {
            if (s.Program == Budget) continue;
            if (s.Program == System)
            {
                if (s.Data.Length != 12 || BinaryPrimitives.ReadUInt32LittleEndian(s.Data) != 2 || s.Accounts[0] != t.Payer) return "invalid instruction data";
                var v = (long)BinaryPrimitives.ReadUInt64LittleEndian(s.Data.AsSpan(4));
                if (Coins.GetValueOrDefault(s.Accounts[0]) < v) return "insufficient lamports";
                Coins[s.Accounts[0]] -= v;
                Coins[s.Accounts[1]] = Coins.GetValueOrDefault(s.Accounts[1]) + v;
            }
            else if (s.Program == Opener)
            {
                if (s.Data is not [1] || s.Accounts.Length != 6 || s.Accounts[0] != t.Payer || s.Accounts[4] != System || s.Accounts[5] != Tokens || s.Accounts[1] != Base58.Encode(SolAddress.TokenAccount(SolAddress.Bytes(s.Accounts[2]), SolAddress.Bytes(s.Accounts[3])))) return "invalid seeds";
                if (Holders.ContainsKey(s.Accounts[1])) continue;
                Coins[t.Payer] -= TokenRent;
                Open(s.Accounts[3], s.Accounts[2]);
            }
            else if (s.Program == Tokens)
            {
                if (s.Data.Length != 10 || s.Data[0] != 12 || s.Data[9] != 6 || s.Accounts.Length != 4) return "invalid token instruction";
                var v = BinaryPrimitives.ReadUInt64LittleEndian(s.Data.AsSpan(1));
                if (!Holders.TryGetValue(s.Accounts[0], out var from) || !Holders.TryGetValue(s.Accounts[2], out var to) || from.Mint != s.Accounts[1] || to.Mint != s.Accounts[1]) return "invalid account data";
                if (from.Owner != s.Accounts[3] || from.Owner != t.Payer) return "owner does not match";
                if (from.Value < v) return "insufficient funds";
                from.Value -= v; to.Value += v;
            }
            else return "unknown program";
        }
        return Coins.Values.Any(v => v is not 0 and < Rent) ? "insufficient funds for rent" : null;
    }

    protected override JsonNode Answer(string path, JsonElement b)
    {
        var a = b.GetProperty("params");
        try { return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = Answer(b.GetProperty("method").GetString()!, a, new JsonObject { ["slot"] = Slot }) }; }
        catch (InvalidDataException e) { return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = new JsonObject { ["code"] = -32002, ["message"] = "Transaction simulation failed: " + e.Message } }; }
    }

    private JsonNode? Answer(string method, JsonElement a, JsonObject context)
    {
        JsonObject With(JsonNode? value) => new() { ["context"] = context, ["value"] = value };
        switch (method)
        {
            case "getGenesisHash": return SolNetwork.Current.Genesis;
            case "getBlockHeight": return Height;
            case "getMinimumBalanceForRentExemption": return a[0].GetInt32() == 0 ? Rent : a[0].GetInt32() == 165 ? TokenRent : throw new Exception("size");
            case "getLatestBlockhash":
                var hash = Base58.Encode(SHA256.HashData(BitConverter.GetBytes(Height)));
                _hashes[hash] = Height + 150;
                return With(new JsonObject { ["blockhash"] = hash, ["lastValidBlockHeight"] = Height + 150 });
            case "getFeeForMessage": return With(FeeOf(Read(Convert.FromBase64String(a[0].GetString()!)).Steps));
            case "getRecentPrioritizationFees": return new JsonArray([.. Enumerable.Range(0, 4).Select(i => (JsonNode)new JsonObject { ["slot"] = Slot - i, ["prioritizationFee"] = i * 10 })]);
            case "getSignatureStatuses": return With(new JsonArray([.. a[0].EnumerateArray().Select(s => Done.TryGetValue(s.GetString()!, out var d) ? (JsonNode)new JsonObject { ["slot"] = d.Slot, ["confirmationStatus"] = "confirmed" } : null)]));
            case "getTransaction": return Done.TryGetValue(a[0].GetString()!, out var t) ? new JsonObject { ["slot"] = t.Slot, ["meta"] = t.Meta.DeepClone() } : null;
            case "getMultipleAccounts": return With(new JsonArray([.. a[0].EnumerateArray().Select(x => AccountOf(x.GetString()!))]));
            case "sendTransaction": return Take(Convert.FromBase64String(a[0].GetString()!));
        }
        throw new Exception(method);
    }

    private JsonNode? AccountOf(string at)
    {
        JsonObject Of(long coins, string owner, byte[] data, bool program = false) => new() { ["lamports"] = coins, ["owner"] = owner, ["executable"] = program, ["data"] = new JsonArray(Convert.ToBase64String(data), "base64") };
        if (at == Usdc) return Of(1_461_600, Tokens, new byte[82]);
        if (Holders.TryGetValue(at, out var h)) return Of(TokenRent, Tokens, [.. SolAddress.Bytes(h.Mint), .. SolAddress.Bytes(h.Owner), .. BitConverter.GetBytes(h.Value), .. new byte[93]]);
        return Coins.GetValueOrDefault(at) is > 0 and var c ? Of(c, System, []) : null;
    }

    // ---- a reader of its own, so that a mistake in the writer cannot hide

    private (string[] Keys, byte[] Hash, Step[] Steps) Read(byte[] m)
    {
        int at = 3;
        byte[] Get(int n) { var r = m[at..(at + n)]; at += n; return r; }
        int Count() { int v = 0; for (int s = 0; ; s += 7) { var x = m[at++]; v |= (x & 127) << s; if (x < 128) return v; } }
        string[] keys = [.. Enumerable.Range(0, Count()).Select(_ => Base58.Encode(Get(32)))];
        if (keys.Distinct().Count() != keys.Length) throw new InvalidDataException("account loaded twice");
        var hash = Get(32);
        bool Writes(int i) => i < m[0] ? i < m[0] - m[1] : i < keys.Length - m[2];
        var steps = new List<Step>();
        for (int n = Count(); n > 0; n--)
        {
            int program = Get(1)[0];
            var accounts = Get(Count());
            var data = Get(Count());
            if (Writes(program)) throw new InvalidDataException("a program cannot change");
            // Every account that changes must be marked, and the owner of what is sent must sign.
            int[] change = keys[program] == Budget ? [] : keys[program] == Tokens ? [0, 2] : [0, 1];
            if (change.Any(i => !Writes(accounts[i])) || keys[program] != Budget && accounts[keys[program] == Tokens ? 3 : 0] >= m[0]) throw new InvalidDataException("missing right for an account");
            if (keys[program] == Tokens && Writes(accounts[1])) throw new InvalidDataException("the token itself does not change");
            steps.Add(new(keys[program], [.. accounts.Select(i => keys[i])], data));
        }
        if (at != m.Length || m[0] != 1 || m[1] != 0) throw new InvalidDataException("failed to deserialize");
        return (keys, hash, [.. steps]);
    }

    private string Take(byte[] raw)
    {
        if (raw[0] != 1) throw new InvalidDataException("one signature expected");
        var (sig, message) = (raw[1..65], raw[65..]);
        var id = Base58.Encode(sig);
        var (keys, hash, steps) = Read(message);
        if (!Ed25519.Verify(sig, message, SolAddress.Bytes(keys[0]))) throw new InvalidDataException("signature verification failure");
        if (Done.ContainsKey(id)) throw new InvalidDataException("This transaction has already been processed");
        if (!_hashes.TryGetValue(Base58.Encode(hash), out var until) || until < Height) throw new InvalidDataException("Blockhash not found");
        if (Coins.GetValueOrDefault(keys[0]) < FeeOf(steps)) throw new InvalidDataException("Attempt to debit an account but found no record of a prior credit.");
        if (!Forgets && Pool.All(t => t.Id != id)) Pool.Add(new(id, keys[0], steps, until));
        return id;
    }
}
