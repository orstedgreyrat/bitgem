// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/finality/chain.h>

#include <bitgem/crypto/mldsa.h>
#include <crypto/sha256.h>
#include <span.h>

#include <algorithm>

namespace gemfinal {
namespace {

constexpr std::array<unsigned char, 4> TAG{'G', 'E', 'M', 'S'};
constexpr size_t KEY{mldsa44::PUBLIC_KEY_SIZE};
constexpr size_t SIG{mldsa44::SIGNATURE_SIZE};

void Put(std::vector<unsigned char>& r, uint32_t v, int bytes)
{
    for (int i = 0; i < bytes; ++i) r.push_back(static_cast<unsigned char>(v >> (8 * i)));
}
void Put(std::vector<unsigned char>& r, std::span<const unsigned char> b) { r.insert(r.end(), b.begin(), b.end()); }

/** Reads a record from the front; any shortfall makes it bad. */
struct Reader {
    std::span<const unsigned char> rest;
    bool ok{true};
    std::span<const unsigned char> Take(size_t n)
    {
        if (rest.size() < n) {
            ok = false;
            return {};
        }
        auto r = rest.first(n);
        rest = rest.subspan(n);
        return r;
    }
    uint32_t Num(int bytes)
    {
        auto b = Take(bytes);
        uint32_t v = 0;
        for (size_t i = 0; i < b.size(); ++i) v |= uint32_t{b[i]} << (8 * i);
        return v;
    }
    uint256 Hash()
    {
        auto b = Take(32);
        uint256 h;
        if (ok) std::copy(b.begin(), b.end(), h.begin());
        return h;
    }
    bool Done() const { return ok && rest.empty(); }
};

/** The owner that an output pays to: gem1z... or gem2z... */
std::optional<Owner> PaidTo(const CTxOut& out)
{
    int version;
    std::vector<unsigned char> program;
    if (!out.scriptPubKey.IsWitnessProgram(version, program) || (version != 2 && version != 5) || program.size() != 32) return std::nullopt;
    return Owner{uint256{program}, version == 5};
}

bool IsOwnerInput(const CTxOut& coin, const Owner& owner) { return PaidTo(coin) == owner; }

} // namespace

CScript LockScript(int end, const Owner& owner)
{
    if (owner.vault) {
        std::vector<unsigned char> height;
        Put(height, static_cast<uint32_t>(end), 4);
        return CScript(height.begin(), height.end());
    }
    return CScript() << int64_t{end} << OP_CHECKLOCKTIMEVERIFY << OP_DROP << OP_DUP << OP_SHA256
                     << std::vector<unsigned char>(owner.key.begin(), owner.key.end()) << OP_EQUALVERIFY << OP_CHECKSIG;
}

CScript LockOutput(int end, const Owner& owner)
{
    const CScript s = LockScript(end, owner);
    uint256 h;
    CSHA256 hasher;
    hasher.Write(s.data(), s.size());
    if (owner.vault) hasher.Write(owner.key.begin(), 32);
    hasher.Finalize(h.begin());
    return CScript() << (owner.vault ? OP_6 : OP_3) << std::vector<unsigned char>(h.begin(), h.end());
}

Id OutputId(const COutPoint& out)
{
    unsigned char n[4];
    for (int i = 0; i < 4; ++i) n[i] = static_cast<unsigned char>(out.n >> (8 * i));
    Id id;
    CSHA256().Write(UCharCast(out.hash.begin()), 32).Write(n, 4).Finalize(id.begin());
    return id;
}

CScript RecordOutput(std::span<const unsigned char> record)
{
    std::vector<unsigned char> all(TAG.begin(), TAG.end());
    all.insert(all.end(), record.begin(), record.end());
    CScript s;
    s << OP_RETURN;
    for (size_t i = 0; i < all.size(); i += MAX_SCRIPT_ELEMENT_SIZE) {
        const size_t n = std::min<size_t>(MAX_SCRIPT_ELEMENT_SIZE, all.size() - i);
        s << std::vector<unsigned char>(all.begin() + i, all.begin() + i + n);
    }
    return s;
}

std::optional<std::vector<unsigned char>> ReadRecord(const CScript& script)
{
    if (script.empty() || script[0] != OP_RETURN) return std::nullopt;
    std::vector<unsigned char> all, push;
    opcodetype op;
    for (auto it = script.begin() + 1; it < script.end();) {
        if (!script.GetOp(it, op, push) || op > OP_PUSHDATA4) return std::nullopt;
        all.insert(all.end(), push.begin(), push.end());
    }
    if (all.size() < TAG.size() + 1 || !std::equal(TAG.begin(), TAG.end(), all.begin())) return std::nullopt;
    all.erase(all.begin(), all.begin() + TAG.size());
    return all;
}

std::vector<unsigned char> TicketRecord(uint8_t vout, Lock lock, const Id& validator, int end, const Owner& owner)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::TICKET), vout, static_cast<unsigned char>(static_cast<uint8_t>(lock) | (owner.vault ? OWNER_IS_VAULT : 0))};
    Put(r, validator);
    Put(r, static_cast<uint32_t>(end), 4);
    Put(r, owner.key);
    return r;
}

std::vector<unsigned char> BondRecord(uint8_t vout, int commission_bp, int end, const uint256& owner,
                                      std::span<const unsigned char> validator_key, std::span<const unsigned char> signature)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::BOND), vout};
    Put(r, static_cast<uint32_t>(commission_bp), 2);
    Put(r, static_cast<uint32_t>(end), 4);
    Put(r, owner);
    Put(r, validator_key);
    Put(r, signature);
    return r;
}

std::vector<unsigned char> OpenBondRecord(uint8_t vout, int commission_bp, uint8_t period, bool renew, const Owner& owner, const Owner& payee,
                                          std::span<const unsigned char> validator_key, std::span<const unsigned char> signature)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::OPEN_BOND), vout};
    Put(r, static_cast<uint32_t>(commission_bp), 2);
    Put(r, PeriodByte(period, owner, payee), 1);
    Put(r, renew ? 1 : 0, 1);
    Put(r, owner.key);
    Put(r, payee.key);
    Put(r, validator_key);
    Put(r, signature);
    return r;
}

std::vector<unsigned char> BondOrderRecord(const Id& validator, BondOrder order)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::BOND_ORDER)};
    Put(r, validator);
    Put(r, static_cast<uint32_t>(order), 1);
    return r;
}

std::vector<unsigned char> BondAddRecord(uint8_t vout, const Id& validator)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::BOND_ADD), vout};
    Put(r, validator);
    return r;
}

std::optional<BondAdd> FindBondAdd(const Ledger& ledger, const CTransaction& tx)
{
    std::optional<BondAdd> found;
    for (const CTxOut& out : tx.vout) {
        const auto rec = ReadRecord(out.scriptPubKey);
        if (!rec) continue;
        Reader r{*rec};
        if (static_cast<Kind>(r.Num(1)) != Kind::BOND_ADD) continue;
        // Two of them could put two bonds into one output.
        if (found) return std::nullopt;
        const uint32_t n = r.Num(1);
        const Id id = r.Hash();
        const Validator* v = r.Done() ? ledger.GetValidator(id) : nullptr;
        if (!v || !v->open || v->released || n >= tx.vout.size()) return std::nullopt;
        if (tx.vout[n].scriptPubKey != LockOutput(0, v->owner) || tx.vout[n].nValue < v->bond + TICKET_PRICE || tx.vout[n].nValue > MAX_MONEY) return std::nullopt;
        if (std::none_of(tx.vin.begin(), tx.vin.end(), [&](const CTxIn& in) { return OutputId(in.prevout) == v->bond_output; })) return std::nullopt;
        found = BondAdd{id, v->bond_output, n};
    }
    return found;
}

bool MaySpend(const Ledger& ledger, const CTransaction& tx, int height)
{
    std::optional<BondAdd> add;
    bool looked{false};
    for (const CTxIn& in : tx.vin) {
        const Id id = OutputId(in.prevout);
        if (ledger.MaySpend(id, height)) continue;
        if (!looked) add = FindBondAdd(ledger, tx);
        looked = true;
        if (!add || add->from != id) return false;
    }
    return true;
}

CAmount RewardOf(const Ledger& ledger, const CTransaction& tx)
{
    const auto add = FindBondAdd(ledger, tx);
    CAmount reward = 0;
    for (const CTxIn& in : tx.vin) {
        const Id id = OutputId(in.prevout);
        if (!add || add->from != id) reward += ledger.RewardOf(id);
    }
    return reward;
}

std::vector<unsigned char> DelegateRecord(const COutPoint& ticket, const Id& validator)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::DELEGATE)};
    const uint256 txid = ticket.hash.ToUint256();
    Put(r, txid);
    Put(r, ticket.n, 4);
    Put(r, validator);
    return r;
}

std::vector<unsigned char> SealRecord(int height, const uint256& block_hash, std::span<const unsigned char> validator_key,
                                      std::span<const unsigned char> signature)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::SEAL)};
    Put(r, static_cast<uint32_t>(height), 4);
    Put(r, block_hash);
    Put(r, validator_key);
    Put(r, signature);
    return r;
}

std::vector<unsigned char> DoubleSealRecord(int height, std::span<const unsigned char> validator_key, const uint256& hash_a,
                                            std::span<const unsigned char> sig_a, const uint256& hash_b, std::span<const unsigned char> sig_b)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::DOUBLE_SEAL)};
    Put(r, static_cast<uint32_t>(height), 4);
    Put(r, validator_key);
    Put(r, hash_a);
    Put(r, sig_a);
    Put(r, hash_b);
    Put(r, sig_b);
    return r;
}

std::vector<SealInfo> SealsIn(const CBlock& block)
{
    std::vector<SealInfo> seals;
    for (const auto& tx : block.vtx) {
        for (const CTxOut& out : tx->vout) {
            const auto rec = ReadRecord(out.scriptPubKey);
            if (!rec) continue;
            Reader r{*rec};
            if (static_cast<Kind>(r.Num(1)) != Kind::SEAL) continue;
            const int h = static_cast<int>(r.Num(4));
            const uint256 hash = r.Hash();
            const auto key = r.Take(KEY);
            const auto sig = r.Take(SIG);
            if (!r.Done()) continue;
            if (!mldsa44::Verify(sig, SealMessage(h, hash), key)) continue;
            seals.push_back(SealInfo{h, hash, std::vector<unsigned char>(key.begin(), key.end())});
        }
    }
    return seals;
}

std::vector<unsigned char> NameRecord(uint32_t count, std::string_view name, std::span<const unsigned char> validator_key,
                                      std::span<const unsigned char> signature)
{
    std::vector<unsigned char> r{static_cast<unsigned char>(Kind::NAME)};
    Put(r, count, 4);
    Put(r, static_cast<uint32_t>(name.size()), 1);
    r.insert(r.end(), name.begin(), name.end());
    Put(r, validator_key);
    Put(r, signature);
    return r;
}

void BeginBlock(Ledger& ledger, const CBlock& block, int height, const HashAt& hash_at, CAmount reward, CAmount mined)
{
    ledger.PayOut(height);
    const int prepared = ledger.PreparedHeight();
    if (!block.vtx.empty()) {
        std::set<Owner> paid;
        for (const CTxOut& out : block.vtx[0]->vout) {
            if (const auto to{PaidTo(out)}; to && out.nValue > 0) paid.insert(*to);
        }
        ledger.Mined(paid, height);
    }
    for (const auto& tx : block.vtx) {
        for (const CTxOut& out : tx->vout) {
            auto rec = ReadRecord(out.scriptPubKey);
            if (!rec) continue;
            Reader r{*rec};
            const auto kind = static_cast<Kind>(r.Num(1));
            if (kind == Kind::SEAL) {
                const int h = static_cast<int>(r.Num(4));
                const uint256 hash = r.Hash();
                const auto key = r.Take(KEY);
                const auto sig = r.Take(SIG);
                // Seals of the prepared checkpoint for this chain's block, in the 12 blocks after it.
                if (!r.Done() || h != prepared || height <= h || height > h + CHECKPOINT_INTERVAL || hash != hash_at(h)) continue;
                ledger.AddSeal(h, hash, key, sig);
            } else if (kind == Kind::DOUBLE_SEAL) {
                const int h = static_cast<int>(r.Num(4));
                const auto key = r.Take(KEY);
                const uint256 a = r.Hash();
                const auto sig_a = r.Take(SIG);
                const uint256 b = r.Hash();
                const auto sig_b = r.Take(SIG);
                if (r.Done()) ledger.ProveDoubleSeal(h, key, a, sig_a, b, sig_b, height);
            }
        }
    }
    if (height % CHECKPOINT_INTERVAL == 0) {
        const int closing = height - CHECKPOINT_INTERVAL;
        if (closing >= 0 && prepared == closing) {
            ledger.Finalize(closing, hash_at(closing), reward, mined);
        } else {
            ledger.AddUnminted(reward);
        }
    }
}

CAmount ApplyTx(Ledger& ledger, const CTransaction& tx, std::span<const CTxOut> spent, int height)
{
    // First of all: no other record can take the output that now holds the bond.
    if (const auto add = FindBondAdd(ledger, tx)) {
        ledger.AddToBond(add->validator, OutputId(COutPoint{tx.GetHash(), add->vout}), tx.vout[add->vout].nValue, height);
    }
    CAmount reward = 0;
    for (const CTxIn& in : tx.vin) reward += ledger.Release(OutputId(in.prevout), height);

    for (const CTxOut& out : tx.vout) {
        auto rec = ReadRecord(out.scriptPubKey);
        if (!rec) continue;
        Reader r{*rec};
        const auto kind = static_cast<Kind>(r.Num(1));
        if (kind == Kind::TICKET) {
            const uint32_t n = r.Num(1);
            const uint32_t kind_of_lock = r.Num(1);
            const uint32_t lock = kind_of_lock & ~uint32_t{OWNER_IS_VAULT};
            const Id validator = r.Hash();
            const int end = static_cast<int>(r.Num(4));
            const Owner owner{r.Hash(), (kind_of_lock & OWNER_IS_VAULT) != 0};
            if (!r.Done() || n >= tx.vout.size() || lock >= LOCK_BLOCKS.size()) continue;
            if (tx.vout[n].scriptPubKey != LockOutput(end, owner)) continue;
            ledger.AddTicket(OutputId(COutPoint{tx.GetHash(), n}), owner, tx.vout[n].nValue, static_cast<Lock>(lock), height, end, validator);
        } else if (kind == Kind::BOND) {
            const uint32_t n = r.Num(1);
            const int commission = static_cast<int>(r.Num(2));
            const int end = static_cast<int>(r.Num(4));
            const uint256 owner = r.Hash();
            const auto key = r.Take(KEY);
            const auto sig = r.Take(SIG);
            // The first kind of bond, with a fixed end: only before open bonds.
            if (!r.Done() || height >= ledger.OpenBondHeight() || n >= tx.vout.size() || tx.vout[n].scriptPubKey != LockOutput(end, owner)) continue;
            if (!mldsa44::Verify(sig, BondMessage(owner, commission, end), key)) continue;
            ledger.AddValidator(KeyHash(key), owner, OutputId(COutPoint{tx.GetHash(), n}), tx.vout[n].nValue, commission, height, end);
        } else if (kind == Kind::OPEN_BOND) {
            const uint32_t n = r.Num(1);
            const int commission = static_cast<int>(r.Num(2));
            const uint32_t kind_of_lock = r.Num(1);
            const uint32_t period = kind_of_lock & ~uint32_t{OWNER_IS_VAULT | PAYEE_IS_VAULT};
            const uint32_t renew = r.Num(1);
            const Owner owner{r.Hash(), (kind_of_lock & OWNER_IS_VAULT) != 0};
            const Owner payee{r.Hash(), (kind_of_lock & PAYEE_IS_VAULT) != 0};
            const auto key = r.Take(KEY);
            const auto sig = r.Take(SIG);
            if (!r.Done() || renew > 1 || n >= tx.vout.size() || tx.vout[n].scriptPubKey != LockOutput(0, owner)) continue;
            // Nobody becomes a validator in the name of somebody else's address: its key signs this transaction too.
            if (std::none_of(spent.begin(), spent.end(), [&](const CTxOut& c) { return IsOwnerInput(c, owner); })) continue;
            if (!mldsa44::Verify(sig, OpenBondMessage(owner, payee, commission, static_cast<uint8_t>(period), renew == 1), key)) continue;
            ledger.AddOpenValidator(KeyHash(key), owner, payee, OutputId(COutPoint{tx.GetHash(), n}), tx.vout[n].nValue, commission, height, static_cast<uint8_t>(period), renew == 1);
        } else if (kind == Kind::BOND_ORDER) {
            const Id validator = r.Hash();
            const auto order = static_cast<BondOrder>(r.Num(1));
            const Validator* v = r.Done() ? ledger.GetValidator(validator) : nullptr;
            if (!v || std::none_of(spent.begin(), spent.end(), [&](const CTxOut& c) { return IsOwnerInput(c, v->owner); })) continue;
            if (order == BondOrder::REDEEM) ledger.Redeem(validator, height);
            else if (order == BondOrder::RENEW || order == BondOrder::STOP_RENEWING) ledger.SetRenew(validator, order == BondOrder::RENEW, height);
        } else if (kind == Kind::DELEGATE) {
            const uint256 txid = r.Hash();
            const uint32_t n = r.Num(4);
            const Id validator = r.Hash();
            if (!r.Done()) continue;
            const Id ticket = OutputId(COutPoint{Txid::FromUint256(txid), n});
            const Ticket* t = ledger.GetTicket(ticket);
            if (!t || std::none_of(spent.begin(), spent.end(), [&](const CTxOut& c) { return IsOwnerInput(c, t->owner); })) continue;
            ledger.Delegate(ticket, validator);
        } else if (kind == Kind::NAME) {
            const uint32_t count = r.Num(4);
            const auto raw = r.Take(r.Num(1));
            const std::string name{raw.begin(), raw.end()};
            const auto key = r.Take(KEY);
            const auto sig = r.Take(SIG);
            if (!r.Done() || !IsValidName(name) || !mldsa44::Verify(sig, NameMessage(count, name), key)) continue;
            ledger.SetName(KeyHash(key), count, name);
        }
    }
    return reward;
}

void EndBlock(Ledger& ledger, int height)
{
    ledger.Renew(height);
    if (height % CHECKPOINT_INTERVAL == 0) ledger.Prepare(height);
}

} // namespace gemfinal
