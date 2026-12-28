// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/evm/store.h>

#include <bitgem/evm/calls.h>
#include <chain.h>
#include <coins.h>
#include <primitives/block.h>
#include <consensus/params.h>
#include <logging.h>
#include <serialize.h>
#include <streams.h>

#include <array>
#include <cstring>
#include <map>
#include <string>

namespace gemevm {
namespace {

constexpr uint8_t DB_ACCOUNT{'a'}, DB_SLOT{'s'}, DB_UNDO{'u'}, DB_BEST{'B'}, DB_HEIGHT{'H'}, DB_DEPOSITS{'D'}, DB_RECEIPT{'r'}, DB_BLOCK_RECEIPTS{'h'};

using Addr = std::array<unsigned char, 20>;
using Word = std::array<unsigned char, 32>;
Addr ToAddr(const address& a) { Addr r; std::memcpy(r.data(), a.bytes, 20); return r; }
address FromAddr(const Addr& a) { address r; std::memcpy(r.bytes, a.data(), 20); return r; }
Word ToWord(const bytes32& w) { Word r; std::memcpy(r.data(), w.bytes, 32); return r; }
bytes32 FromWord(const Word& w) { bytes32 r; std::memcpy(r.bytes, w.data(), 32); return r; }

/** A storage slot: its account and its key. */
struct SlotKey {
    uint8_t tag{DB_SLOT};
    Addr a{};
    Word k{};
    SERIALIZE_METHODS(SlotKey, obj) { READWRITE(obj.tag, obj.a, obj.k); }
};

/** Heights in big endian, so that the undo entries are in the order of the blocks. */
struct UndoKey {
    uint32_t height;
    uint256 hash;
    template <typename S> void Serialize(S& s) const { s << DB_UNDO; ser_writedata32be(s, height); s << hash; }
    template <typename S> void Unserialize(S& s) { uint8_t t; s >> t; height = ser_readdata32be(s); s >> hash; }
};

/** The calls of a block, by height and block, so that a reorganization or old age removes them. */
struct BlockReceiptsKey {
    uint32_t height;
    uint256 hash;
    template <typename S> void Serialize(S& s) const { s << DB_BLOCK_RECEIPTS; ser_writedata32be(s, height); s << hash; }
    template <typename S> void Unserialize(S& s) { uint8_t t; s >> t; height = ser_readdata32be(s); s >> hash; }
};

struct DiskLog {
    Addr addr{};
    std::vector<Word> topics;
    std::vector<uint8_t> data;
    SERIALIZE_METHODS(DiskLog, obj) { READWRITE(obj.addr, obj.topics, obj.data); }
};

struct DiskWithdrawal {
    uint8_t version{0};
    Word program{};
    CAmount value{0};
    SERIALIZE_METHODS(DiskWithdrawal, obj) { READWRITE(obj.version, obj.program, obj.value); }
};

struct DiskReceipt {
    uint256 block;
    int32_t height{0};
    Addr sender{}, to{}, created{};
    CAmount gem_in{0}, value{0};
    uint8_t outcome{0};
    int32_t status{0};
    int64_t gas_used{0};
    CAmount gas_refund{0}, deposit{0};
    std::vector<uint8_t> output;
    std::vector<DiskLog> logs;
    std::vector<DiskWithdrawal> withdrawals;
    SERIALIZE_METHODS(DiskReceipt, obj)
    {
        READWRITE(obj.block, obj.height, obj.sender, obj.to, obj.created, obj.gem_in, obj.value, obj.outcome, obj.status,
                  obj.gas_used, obj.gas_refund, obj.deposit, obj.output, obj.logs, obj.withdrawals);
    }
};

struct DiskAccount {
    CAmount balance{0};
    uint64_t nonce{0};
    std::vector<unsigned char> code;
    uint8_t closed{0};
    SERIALIZE_METHODS(DiskAccount, obj) { READWRITE(obj.balance, obj.nonce, obj.code, obj.closed); }
};

DiskAccount ToDisk(const Account& x) { return {x.balance, x.nonce, std::vector<unsigned char>(x.code.begin(), x.code.end()), uint8_t(x.closed)}; }
Account FromDisk(const DiskAccount& d)
{
    Account x;
    x.balance = d.balance;
    x.nonce = d.nonce;
    x.code.assign(d.code.begin(), d.code.end());
    x.closed = d.closed != 0;
    x.code_hash = x.closed ? bytes32{} : CodeHash(x.code);
    return x;
}

struct DiskUndo {
    std::vector<std::pair<Addr, std::optional<DiskAccount>>> accounts;
    std::vector<std::tuple<Addr, Word, Word>> slots;
    CAmount deposits{0};
    uint64_t bytes{0};
    template <typename S> void Serialize(S& s) const
    {
        WriteCompactSize(s, accounts.size());
        for (const auto& [a, x] : accounts) {
            s << a << bool{x.has_value()};
            if (x) s << *x;
        }
        WriteCompactSize(s, slots.size());
        for (const auto& [a, k, v] : slots) s << a << k << v;
        s << deposits << bytes;
    }
    template <typename S> void Unserialize(S& s)
    {
        for (uint64_t n = ReadCompactSize(s); n--;) {
            Addr a;
            bool has;
            s >> a >> has;
            std::optional<DiskAccount> x;
            if (has) { x.emplace(); s >> *x; }
            accounts.emplace_back(a, std::move(x));
        }
        for (uint64_t n = ReadCompactSize(s); n--;) {
            Addr a;
            Word k, v;
            s >> a >> k >> v;
            slots.emplace_back(a, k, v);
        }
        s >> deposits >> bytes;
    }
};

/** The undo of a block, with the block before it. */
struct UndoRecord {
    uint256 prev;
    DiskUndo undo;
    SERIALIZE_METHODS(UndoRecord, obj) { READWRITE(obj.prev, obj.undo); }
};

DiskUndo ToDisk(const BlockUndo& u)
{
    DiskUndo d;
    for (const auto& [a, x] : u.accounts) d.accounts.emplace_back(ToAddr(a), x ? std::optional{ToDisk(*x)} : std::nullopt);
    for (const auto& [a, k, v] : u.slots) d.slots.emplace_back(ToAddr(a), ToWord(k), ToWord(v));
    d.deposits = u.deposits;
    d.bytes = u.bytes;
    return d;
}

BlockUndo FromDisk(const DiskUndo& d)
{
    BlockUndo u;
    for (const auto& [a, x] : d.accounts) u.accounts.emplace_back(FromAddr(a), x ? std::optional{FromDisk(*x)} : std::nullopt);
    for (const auto& [a, k, v] : d.slots) u.slots.emplace_back(FromAddr(a), FromWord(k), FromWord(v));
    u.deposits = d.deposits;
    u.bytes = d.bytes;
    return u;
}

} // namespace

std::optional<CallReceipt> Accounts::ReadReceipt(const uint256& txid) const
{
    DiskReceipt d;
    if (!db || !db->Read(std::make_pair(DB_RECEIPT, txid), d)) return std::nullopt;
    CallReceipt c;
    c.txid = txid;
    c.block = d.block;
    c.height = d.height;
    c.sender = FromAddr(d.sender);
    c.to = FromAddr(d.to);
    c.gem_in = d.gem_in;
    c.value = d.value;
    c.receipt.valid = true;
    c.receipt.created = FromAddr(d.created);
    c.receipt.outcome = Outcome(d.outcome);
    c.receipt.status = evmc_status_code(d.status);
    c.receipt.gas_used = d.gas_used;
    c.receipt.gas_refund = d.gas_refund;
    c.receipt.deposit = d.deposit;
    c.receipt.output = d.output;
    for (const auto& l : d.logs) {
        Log log;
        log.addr = FromAddr(l.addr);
        log.data = l.data;
        for (const auto& t : l.topics) log.topics.push_back(FromWord(t));
        c.receipt.logs.push_back(std::move(log));
    }
    for (const auto& w : d.withdrawals) c.receipt.withdrawals.push_back({w.version, FromWord(w.program), w.value});
    return c;
}

std::vector<unsigned char> SaveState(const State& state)
{
    // In the order of the addresses and keys, so that every node writes the same bytes.
    std::map<Addr, DiskAccount> accounts;
    for (const auto& [a, x] : state.Accounts()) accounts.emplace(ToAddr(a), ToDisk(x));
    std::map<std::pair<Addr, Word>, Word> slots;
    for (const auto& [a, s] : state.Slots()) {
        for (const auto& [k, v] : s) slots.emplace(std::pair{ToAddr(a), ToWord(k)}, ToWord(v));
    }
    DataStream out;
    out << accounts << slots << state.Deposits();
    const auto bytes{std::as_bytes(std::span{out})};
    return {reinterpret_cast<const unsigned char*>(bytes.data()), reinterpret_cast<const unsigned char*>(bytes.data()) + bytes.size()};
}

std::optional<State> LoadState(std::span<const unsigned char> bytes)
{
    try {
        SpanReader in{bytes};
        std::map<Addr, DiskAccount> accounts;
        std::map<std::pair<Addr, Word>, Word> slots;
        CAmount deposits{0};
        in >> accounts >> slots >> deposits;
        if (!in.empty() || deposits < 0) return std::nullopt;
        State state;
        for (const auto& [a, x] : accounts) state.Load(FromAddr(a), FromDisk(x));
        for (const auto& [key, v] : slots) {
            if (!accounts.contains(key.first)) return std::nullopt;
            state.LoadSlot(FromAddr(key.first), FromWord(key.second), FromWord(v));
        }
        state.LoadTotals(deposits);
        return state;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void Accounts::Open(const fs::path& path, bool in_memory, bool wipe)
{
    state = State{};
    best.SetNull();
    height = 0;
    coins_height = 0;
    db.reset();
    db = std::make_unique<CDBWrapper>(DBParams{.path = path, .cache_bytes = 8 << 20, .memory_only = in_memory, .wipe_data = wipe});
    db->Read(DB_BEST, best);
    db->Read(DB_HEIGHT, height);
    CAmount deposits{0};
    db->Read(DB_DEPOSITS, deposits);
    std::unique_ptr<CDBIterator> it{db->NewIterator()};
    size_t accounts{0}, slots{0};
    for (it->Seek(DB_ACCOUNT); it->Valid(); it->Next()) {
        std::pair<uint8_t, Addr> key;
        if (!it->GetKey(key) || key.first != DB_ACCOUNT) break;
        DiskAccount x;
        if (!it->GetValue(x)) throw dbwrapper_error("account state: bad account entry");
        state.Load(FromAddr(key.second), FromDisk(x));
        ++accounts;
    }
    for (it->Seek(DB_SLOT); it->Valid(); it->Next()) {
        SlotKey key;
        if (!it->GetKey(key) || key.tag != DB_SLOT) break;
        Word v;
        if (!it->GetValue(v)) throw dbwrapper_error("account state: bad slot entry");
        state.LoadSlot(FromAddr(key.a), FromWord(key.k), FromWord(v));
        ++slots;
    }
    state.LoadTotals(deposits);
    LogInfo("Account state of block %s (height %d): %u accounts, %u storage slots", best.IsNull() ? "(none)" : best.ToString(), height, accounts, slots);
}

void Accounts::WriteValues(CDBBatch& batch, const BlockUndo& undo)
{
    for (const auto& [a, was] : undo.accounts) {
        const auto key = std::make_pair(DB_ACCOUNT, ToAddr(a));
        if (const auto* x = state.Find(a)) batch.Write(key, ToDisk(*x));
        else batch.Erase(key);
    }
    for (const auto& [a, k, was] : undo.slots) {
        const auto key = SlotKey{DB_SLOT, ToAddr(a), ToWord(k)};
        const bytes32 v = state.Storage(a, k);
        if (v == bytes32{}) batch.Erase(key);
        else batch.Write(key, ToWord(v));
    }
    batch.Write(DB_DEPOSITS, state.Deposits());
}

void Accounts::WriteBlock(const uint256& hash, int h, const uint256& prev, const BlockUndo& undo, const std::vector<CallReceipt>& receipts)
{
    CDBBatch batch{*db};
    WriteValues(batch, undo);
    if (!receipts.empty()) {
        std::vector<uint256> txids;
        for (const auto& c : receipts) {
            DiskReceipt d;
            d.block = hash;
            d.height = h;
            d.sender = ToAddr(c.sender);
            d.to = ToAddr(c.to);
            d.created = ToAddr(c.receipt.created);
            d.gem_in = c.gem_in;
            d.value = c.value;
            d.outcome = uint8_t(c.receipt.outcome);
            d.status = int32_t(c.receipt.status);
            d.gas_used = c.receipt.gas_used;
            d.gas_refund = c.receipt.gas_refund;
            d.deposit = c.receipt.deposit;
            d.output = c.receipt.output;
            for (const auto& l : c.receipt.logs) {
                DiskLog dl{ToAddr(l.addr), {}, l.data};
                for (const auto& t : l.topics) dl.topics.push_back(ToWord(t));
                d.logs.push_back(std::move(dl));
            }
            for (const auto& w : c.receipt.withdrawals) d.withdrawals.push_back({w.witness_version, ToWord(w.program), w.value});
            batch.Write(std::make_pair(DB_RECEIPT, c.txid), d);
            txids.push_back(c.txid);
        }
        batch.Write(BlockReceiptsKey{uint32_t(h), hash}, txids);
    }
    // Receipts older than about a year.
    if (h > RECEIPT_KEEP) {
        std::unique_ptr<CDBIterator> it{db->NewIterator()};
        for (it->Seek(BlockReceiptsKey{0, uint256{}}); it->Valid(); it->Next()) {
            BlockReceiptsKey key;
            std::vector<uint256> txids;
            if (!it->GetKey(key) || int64_t{key.height} + RECEIPT_KEEP >= h || !it->GetValue(txids)) break;
            for (const auto& t : txids) batch.Erase(std::make_pair(DB_RECEIPT, t));
            batch.Erase(key);
        }
    }
    batch.Write(UndoKey{uint32_t(h), hash}, UndoRecord{prev, ToDisk(undo)});
    batch.Write(DB_BEST, hash);
    batch.Write(DB_HEIGHT, h);
    // Undo that neither a reorganization nor a crash can need any more.
    const int64_t keep_from{std::min<int64_t>(int64_t{h} - UNDO_KEEP, coins_height)};
    if (keep_from > 0) {
        std::unique_ptr<CDBIterator> it{db->NewIterator()};
        for (it->Seek(UndoKey{0, uint256{}}); it->Valid(); it->Next()) {
            UndoKey key;
            if (!it->GetKey(key) || int64_t{key.height} >= keep_from) break;
            batch.Erase(key);
        }
    }
    db->WriteBatch(batch, /*fSync=*/true);
    best = hash;
    height = h;
}

bool Accounts::UndoBlock()
{
    UndoRecord record;
    const UndoKey key{uint32_t(height), best};
    if (height <= 0 || !db->Read(key, record)) return false;
    const BlockUndo undo{FromDisk(record.undo)};
    state.Undo(undo);
    CDBBatch batch{*db};
    WriteValues(batch, undo);
    batch.Erase(key);
    // The receipts of the block go with it.
    if (const BlockReceiptsKey rkey{uint32_t(height), best}; true) {
        std::vector<uint256> txids;
        if (db->Read(rkey, txids)) {
            for (const auto& t : txids) batch.Erase(std::make_pair(DB_RECEIPT, t));
            batch.Erase(rkey);
        }
    }
    batch.Write(DB_BEST, record.prev);
    batch.Write(DB_HEIGHT, height - 1);
    db->WriteBatch(batch, /*fSync=*/true);
    best = record.prev;
    --height;
    return true;
}

bool Accounts::Align(const uint256& hash, int h, const uint256& genesis)
{
    while (best != hash) {
        if (height <= h || !UndoBlock()) {
            if (h != 0) return false;
            // The coins are those of the genesis block, where there are no accounts.
            Replace(State{}, genesis, 0);
            return true;
        }
        LogInfo("Account state taken back to block %d", height);
    }
    return true;
}

void Accounts::Replace(State s, const uint256& block, int h)
{
    CDBBatch batch{*db};
    std::unique_ptr<CDBIterator> it{db->NewIterator()};
    for (it->Seek(DB_ACCOUNT); it->Valid(); it->Next()) {
        std::pair<uint8_t, Addr> key;
        if (!it->GetKey(key) || key.first != DB_ACCOUNT) break;
        batch.Erase(key);
    }
    for (it->Seek(DB_SLOT); it->Valid(); it->Next()) {
        SlotKey key;
        if (!it->GetKey(key) || key.tag != DB_SLOT) break;
        batch.Erase(key);
    }
    for (it->Seek(UndoKey{0, uint256{}}); it->Valid(); it->Next()) {
        UndoKey key;
        if (!it->GetKey(key)) break;
        batch.Erase(key);
    }
    // Receipts belong to the blocks of the old state.
    for (it->Seek(std::make_pair(DB_RECEIPT, uint256{})); it->Valid(); it->Next()) {
        std::pair<uint8_t, uint256> key;
        if (!it->GetKey(key) || key.first != DB_RECEIPT) break;
        batch.Erase(key);
    }
    for (it->Seek(BlockReceiptsKey{0, uint256{}}); it->Valid(); it->Next()) {
        BlockReceiptsKey key;
        if (!it->GetKey(key)) break;
        batch.Erase(key);
    }
    state = std::move(s);
    for (const auto& [a, x] : state.Accounts()) batch.Write(std::make_pair(DB_ACCOUNT, ToAddr(a)), ToDisk(x));
    for (const auto& [a, slots] : state.Slots()) {
        for (const auto& [k, v] : slots) batch.Write(SlotKey{DB_SLOT, ToAddr(a), ToWord(k)}, ToWord(v));
    }
    batch.Write(DB_DEPOSITS, state.Deposits());
    batch.Write(DB_BEST, block);
    batch.Write(DB_HEIGHT, h);
    db->WriteBatch(batch, /*fSync=*/true);
    best = block;
    height = h;
}

namespace {
bytes32 ToBytes32(const uint256& h)
{
    bytes32 r;
    std::memcpy(r.bytes, h.data(), 32);
    return r;
}
} // namespace

Block ContractBlock(const CBlockIndex* prev, const Consensus::Params& params)
{
    Block b;
    b.height = prev ? prev->nHeight + 1 : 0;
    b.time = prev ? prev->GetMedianTimePast() : 0;
    b.chain_id = params.nChainId;
    if (prev) b.prev_hash = ToBytes32(prev->GetBlockHash());
    b.hash_of = [prev](int64_t h) -> bytes32 {
        const CBlockIndex* a{prev ? prev->GetAncestor(h) : nullptr};
        return a ? ToBytes32(a->GetBlockHash()) : bytes32{};
    };
    return b;
}

std::string FillBlock(Accounts& accounts, CBlock& block, const CBlockIndex* prev, const CCoinsViewCache& coins, const Consensus::Params& params, const std::vector<std::pair<gemfinal::Owner, CAmount>>& payouts)
{
    if (accounts.best != prev->GetBlockHash()) return "the account state does not belong to the block before";
    if (block.vtx.size() > 1 && IsSettlement(*block.vtx[1])) block.vtx.erase(block.vtx.begin() + 1);
    const Block contract_block{ContractBlock(prev, params)};
    accounts.state.BeginBlock();
    struct Restore {
        State& s;
        ~Restore() { s.Undo(s.EndBlock()); }
    } restore{accounts.state};
    std::map<COutPoint, CScript> made;
    std::vector<Withdrawal> withdrawals;
    for (size_t i = 1; i < block.vtx.size(); ++i) {
        const CTransaction& tx{*block.vtx[i]};
        std::string error;
        const auto call{ParseCall(tx, [&](size_t j) -> const CScript& {
            const auto it{made.find(tx.vin[j].prevout)};
            return it != made.end() ? it->second : coins.AccessCoin(tx.vin[j].prevout).out.scriptPubKey;
        }, error)};
        if (!error.empty()) return error;
        if (call) {
            const Receipt r{Execute(accounts.state, contract_block, *call)};
            if (!r.valid) return r.error;
            withdrawals.insert(withdrawals.end(), r.withdrawals.begin(), r.withdrawals.end());
        }
        for (uint32_t o = 0; o < tx.vout.size(); ++o) made.emplace(COutPoint{tx.GetHash(), o}, tx.vout[o].scriptPubKey);
    }
    AddPayouts(withdrawals, payouts);
    if (!withdrawals.empty()) block.vtx.insert(block.vtx.begin() + 1, BuildSettlement(prev->nHeight + 1, withdrawals));
    block.hashStateRoot = accounts.state.Root();
    return {};
}

Accounts& NodeAccounts()
{
    static Accounts accounts;
    return accounts;
}

} // namespace gemevm
