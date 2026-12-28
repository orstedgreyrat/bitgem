// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/finality/finality.h>

#include <bitgem/crypto/mldsa.h>
#include <crypto/sha256.h>

#include <algorithm>
#include <string_view>

namespace gemfinal {
namespace {

/** a * b / c without overflow; c > 0. */
CAmount MulDiv(int64_t a, int64_t b, int64_t c)
{
    arith_uint256 r{static_cast<uint64_t>(a)};
    r *= static_cast<uint64_t>(b);
    r /= arith_uint256{static_cast<uint64_t>(c)};
    return static_cast<CAmount>(r.GetLow64());
}

void Put32(std::vector<unsigned char>& m, uint32_t v)
{
    for (int i = 0; i < 4; ++i) m.push_back(static_cast<unsigned char>(v >> (8 * i)));
}

std::vector<unsigned char> Tagged(std::string_view tag)
{
    return {tag.begin(), tag.end()};
}

} // namespace

std::vector<unsigned char> SealMessage(int height, const uint256& block_hash)
{
    auto m = Tagged("Bitgem seal");
    Put32(m, static_cast<uint32_t>(height));
    m.insert(m.end(), block_hash.begin(), block_hash.end());
    return m;
}

std::vector<unsigned char> BondMessage(const uint256& owner, int commission_bp, int end)
{
    auto m = Tagged("Bitgem bond");
    m.insert(m.end(), owner.begin(), owner.end());
    Put32(m, static_cast<uint32_t>(commission_bp));
    Put32(m, static_cast<uint32_t>(end));
    return m;
}

std::vector<unsigned char> OpenBondMessage(const Owner& owner, const Owner& payee, int commission_bp, uint8_t period, bool renew)
{
    auto m = Tagged("Bitgem open bond");
    m.insert(m.end(), owner.key.begin(), owner.key.end());
    m.insert(m.end(), payee.key.begin(), payee.key.end());
    Put32(m, static_cast<uint32_t>(commission_bp));
    m.push_back(PeriodByte(period, owner, payee));
    m.push_back(renew ? 1 : 0);
    return m;
}

std::vector<unsigned char> NameMessage(uint32_t count, std::string_view name)
{
    auto m = Tagged("Bitgem name");
    Put32(m, count);
    m.insert(m.end(), name.begin(), name.end());
    return m;
}

namespace {
bool LetterOrDigit(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'); }

/** Two names that look the same are the same name. */
std::string Fold(std::string_view name)
{
    std::string r;
    for (char c : name) if (LetterOrDigit(c)) r.push_back(c >= 'A' && c <= 'Z' ? static_cast<char>(c + 32) : c);
    return r;
}
} // namespace

bool IsValidName(std::string_view name)
{
    if (name.empty()) return true;
    if (name.size() > MAX_NAME || !LetterOrDigit(name.front()) || !LetterOrDigit(name.back())) return false;
    for (size_t i = 0; i < name.size(); ++i) {
        if (LetterOrDigit(name[i])) continue;
        if ((name[i] != ' ' && name[i] != '-') || !LetterOrDigit(name[i - 1])) return false;
    }
    return true;
}

bool Ledger::NameTaken(const Id& validator, std::string_view name) const
{
    const std::string wanted = Fold(name);
    return !wanted.empty() && std::any_of(m_names.begin(), m_names.end(), [&](const auto& n) {
        if (n.first == validator || Fold(n.second.second) != wanted) return false;
        const Validator* v = GetValidator(n.first);
        return v && !v->removed && !v->released; // the name of a validator that is gone is free again
    });
}

bool Ledger::SetName(const Id& validator, uint32_t count, std::string_view name)
{
    const Validator* v = GetValidator(validator);
    if (!v || v->removed || v->released || !IsValidName(name) || count < NextNameCount(validator) || NameTaken(validator, name)) return false;
    // Take it from validators that are gone, so that it does not come back with them.
    const std::string wanted = Fold(name);
    for (auto& [id, n] : m_names) if (id != validator && !wanted.empty() && Fold(n.second) == wanted) n.second.clear();
    m_names[validator] = {count, std::string{name}};
    return true;
}

std::string Ledger::NameOf(const Id& validator) const
{
    auto it = m_names.find(validator);
    return it == m_names.end() ? "" : it->second.second;
}

uint32_t Ledger::NextNameCount(const Id& validator) const
{
    auto it = m_names.find(validator);
    return it == m_names.end() ? 1 : it->second.first + 1;
}

uint256 KeyHash(std::span<const unsigned char> public_key)
{
    uint256 h;
    CSHA256().Write(public_key.data(), public_key.size()).Finalize(h.begin());
    return h;
}

int64_t Ledger::Weight(const Ticket& t)
{
    return t.amount / TICKET_PRICE * WEIGHT_TENTHS[static_cast<size_t>(t.lock)];
}

int64_t Ledger::BondWeight(const Validator& v)
{
    return (v.bond - v.added) / TICKET_PRICE * (v.open ? BOND_WEIGHT_TENTHS[v.period] : WEIGHT_TENTHS[0]);
}

bool Ledger::AddValidator(const Id& id, const uint256& owner, const Id& bond_output, CAmount bond, int commission_bp, int height, int end)
{
    if (bond < MIN_BOND || bond > MAX_MONEY || end < height + MIN_BOND_LOCK) return false;
    if (commission_bp < 0 || commission_bp > MAX_COMMISSION_BP) return false;
    if (m_barred.contains(id) || m_bonds.contains(bond_output) || m_tickets.contains(bond_output)) return false;
    if (auto it = m_validators.find(id); it != m_validators.end()) {
        // A key gets a new bond only once its old one is spent, so its reward is paid.
        if (!it->second.released || it->second.delegated != 0) return false;
        m_validators.erase(it);
    }
    Validator& v = m_validators[id];
    v.id = id;
    v.owner = owner;
    v.bond_output = bond_output;
    v.bond = bond;
    v.commission_bp = commission_bp;
    v.height = height;
    v.end = end;
    m_bonds[bond_output] = id;
    return true;
}

bool Ledger::AddOpenValidator(const Id& id, const Owner& owner, const Owner& payee, const Id& bond_output, CAmount bond, int commission_bp, int height, uint8_t period, bool renew)
{
    if (height < m_open_bond_height || period >= BOND_BLOCKS.size()) return false;
    if ((owner.vault || payee.vault) && height < m_vault_height) return false;
    if (!AddValidator(id, owner.key, bond_output, bond, commission_bp, height, height + BOND_BLOCKS[period])) return false;
    Validator& v = m_validators.at(id);
    v.owner = owner;
    v.payee = payee;
    v.open = true;
    v.period = period;
    v.renew = renew;
    return true;
}

bool Ledger::AddToBond(const Id& validator, const Id& output, CAmount bond, int height)
{
    auto it = m_validators.find(validator);
    if (it == m_validators.end() || !it->second.open || it->second.released) return false;
    Validator& v = it->second;
    if (bond < v.bond + TICKET_PRICE || bond > MAX_MONEY || m_bonds.contains(output) || m_tickets.contains(output)) return false;
    m_bonds.erase(v.bond_output);
    m_bonds[output] = v.id;
    v.bond_output = output;
    v.added += bond - v.bond;
    v.added_at = height;
    v.bond = bond;
    if (v.exit == 0) v.end = height + BOND_BLOCKS[v.period];
    return true;
}

void Ledger::Mined(const std::set<Owner>& owners, int height)
{
    for (auto& [id, v] : m_validators) if (v.open && !v.released && owners.contains(v.owner)) v.mined = height;
}

bool Ledger::SetRenew(const Id& validator, bool renew, int height)
{
    auto it = m_validators.find(validator);
    if (it == m_validators.end() || !it->second.open || it->second.released || it->second.exit != 0) return false;
    if (!renew && it->second.renew && height > it->second.end - RELEASE_BLOCKS) return false; // too late, it is locked once more
    it->second.renew = renew;
    return true;
}

bool Ledger::Redeem(const Id& validator, int height)
{
    auto it = m_validators.find(validator);
    if (it == m_validators.end()) return false;
    Validator& v = it->second;
    if (!v.open || v.released || v.exit != 0) return false;
    v.exit = height;
    if (height < v.end) v.penalty = v.bond / 100 * EARLY_PENALTY_PCT;
    return true;
}

bool Ledger::MaySpend(const Id& output, int height) const
{
    auto b = m_bonds.find(output);
    if (b == m_bonds.end()) return true;
    const Validator& v = m_validators.at(b->second);
    if (!v.open) return true; // its script keeps the lock
    const auto from = v.SpendFrom();
    return from && height >= *from;
}

void Ledger::Renew(int height)
{
    for (auto& [id, v] : m_validators) {
        if (v.open && v.renew && !v.removed && !v.released && v.exit == 0 && height >= v.end) v.end = height + BOND_BLOCKS[v.period];
    }
}

bool Ledger::AddTicket(const Id& id, const Owner& owner, CAmount amount, Lock lock, int height, int end, const Id& validator)
{
    if (owner.vault && height < m_vault_height) return false;
    if (amount <= 0 || amount > MAX_MONEY || amount % TICKET_PRICE != 0) return false;
    const int lock_blocks = LOCK_BLOCKS[static_cast<size_t>(lock)];
    if (end < height + lock_blocks || end > height + lock_blocks + WAIT_BLOCKS) return false;
    if (m_tickets.contains(id) || m_bonds.contains(id)) return false;
    Ticket& t = m_tickets[id];
    t.id = id;
    t.owner = owner;
    t.amount = amount;
    t.lock = lock;
    t.height = height;
    t.end = end;
    // A ticket for a key that has no bond counts for nobody until it is moved.
    t.validator = m_validators.contains(validator) ? validator : Id{};
    return true;
}

bool Ledger::Delegate(const Id& ticket, const Id& validator)
{
    auto it = m_tickets.find(ticket);
    if (it == m_tickets.end() || it->second.released) return false;
    if (!validator.IsNull() && !m_validators.contains(validator)) return false;
    it->second.validator = validator;
    return true;
}

void Ledger::StartCounting(Ticket& t)
{
    Validator& v = m_validators.at(t.validator);
    t.counting = true;
    t.counted_with = v.id;
    t.snapshot = v.reward_per_weight;
    v.delegated += Weight(t);
}

void Ledger::StopCounting(Ticket& t)
{
    Validator& v = m_validators.at(t.counted_with);
    arith_uint256 gained = v.reward_per_weight - t.snapshot;
    gained *= static_cast<uint64_t>(Weight(t));
    t.earned += static_cast<CAmount>((gained >> 64).GetLow64());
    v.delegated -= Weight(t);
    t.counting = false;
}

CAmount Ledger::TicketReward(const Id& id) const
{
    auto it = m_tickets.find(id);
    if (it == m_tickets.end()) return 0;
    const Ticket& t = it->second;
    if (!t.counting) return t.earned;
    arith_uint256 gained = m_validators.at(t.counted_with).reward_per_weight - t.snapshot;
    gained *= static_cast<uint64_t>(Weight(t));
    return t.earned + static_cast<CAmount>((gained >> 64).GetLow64());
}

CAmount Ledger::RewardOf(const Id& output) const
{
    if (auto t = m_tickets.find(output); t != m_tickets.end()) return t->second.released ? 0 : TicketReward(output);
    if (auto b = m_bonds.find(output); b != m_bonds.end()) {
        const Validator& v = m_validators.at(b->second);
        return v.released ? 0 : v.earned - v.penalty;
    }
    return 0;
}

CAmount Ledger::Release(const Id& output, int height)
{
    if (auto it = m_tickets.find(output); it != m_tickets.end()) {
        Ticket& t = it->second;
        if (t.released || height < t.end) return 0;
        if (t.counting) StopCounting(t);
        t.released = true;
        const CAmount reward = t.earned;
        m_tickets.erase(it);
        return reward;
    }
    if (auto b = m_bonds.find(output); b != m_bonds.end()) {
        Validator& v = m_validators.at(b->second);
        const auto from = v.SpendFrom();
        if (v.released || !from || height < *from) return 0;
        v.released = true;
        const CAmount reward = v.earned - v.penalty;
        m_pot += v.penalty; // now that the bond gave it up, the others can have it
        v.earned = 0;
        v.recent = {};
        m_bonds.erase(b);
        return reward;
    }
    return 0;
}

std::vector<std::pair<Owner, CAmount>> Ledger::Payouts(int height) const
{
    std::vector<std::pair<Owner, CAmount>> payouts;
    if (height % PAYOUT_BLOCKS != 0 || height < m_open_bond_height) return payouts;
    for (const auto& [id, v] : m_validators) {
        if (v.open && !v.released && !v.removed && v.Payable() >= MIN_PAYOUT) payouts.emplace_back(v.payee, v.Payable());
    }
    return payouts;
}

void Ledger::PayOut(int height)
{
    if (height % PAYOUT_BLOCKS != 0 || height < m_open_bond_height) return;
    for (auto& [id, v] : m_validators) {
        if (!v.open || v.released) continue;
        if (const CAmount pay{v.Payable()}; !v.removed && pay >= MIN_PAYOUT) {
            v.earned -= pay;
            v.paid += pay;
        }
        std::rotate(v.recent.rbegin(), v.recent.rbegin() + 1, v.recent.rend());
        v.recent[0] = 0; // the oldest day is held no more: the next payout has it
    }
}

std::vector<Id> Ledger::Prepare(int height)
{
    auto eligible = [&](const Validator& v) {
        if (v.removed || v.released || height < v.height + WAIT_BLOCKS) return false;
        return v.open ? v.exit == 0 && v.mined > 0 && height <= v.mined + MINING_BLOCKS : height < v.end - RELEASE_BLOCKS;
    };
    for (auto& [id, v] : m_validators) {
        if (v.added > 0 && height >= v.added_at + WAIT_BLOCKS) v.added = 0;
    }
    for (auto& [id, t] : m_tickets) {
        const bool live = height >= t.height + WAIT_BLOCKS && height < t.end;
        const auto v = t.validator.IsNull() ? m_validators.end() : m_validators.find(t.validator);
        const bool should = live && v != m_validators.end() && eligible(v->second);
        if (t.counting && (!should || t.counted_with != t.validator)) StopCounting(t);
        if (should && !t.counting) StartCounting(t);
    }
    m_active.clear();
    for (const auto& [id, v] : m_validators) {
        if (eligible(v)) m_active.push_back(id);
    }
    std::sort(m_active.begin(), m_active.end(), [&](const Id& a, const Id& b) {
        const int64_t wa = RawWeight(m_validators.at(a)), wb = RawWeight(m_validators.at(b));
        return wa != wb ? wa > wb : a < b;
    });
    // The cap is 5% of the weight of every validator that may be active.
    int64_t total = 0;
    for (const Id& id : m_active) total += RawWeight(m_validators.at(id));
    m_total = total;
    if (m_active.size() > MAX_ACTIVE) m_active.resize(MAX_ACTIVE);
    m_active_height = height;
    m_seals.clear();
    return m_active;
}

int64_t Ledger::CountedWeight(const Id& validator) const
{
    auto it = m_validators.find(validator);
    if (it == m_validators.end()) return 0;
    return std::min(RawWeight(it->second), m_total * CAP_BP / 10000);
}

bool Ledger::WouldPassCap(const Id& validator, int64_t weight) const
{
    auto it = m_validators.find(validator);
    if (it == m_validators.end()) return true;
    return (RawWeight(it->second) + weight) * 10000 > (m_total + weight) * CAP_BP;
}

bool Ledger::Started(CAmount mined) const
{
    CAmount locked = 0;
    int64_t tickets = 0;
    for (const auto& [id, t] : m_tickets) {
        if (!t.counting) continue;
        locked += t.amount;
        tickets += t.amount / TICKET_PRICE;
    }
    for (const Id& id : m_active) locked += m_validators.at(id).bond;
    return locked > 0 && tickets >= m_start_tickets && MulDiv(locked, 10000, 1) >= MulDiv(mined, START_SHARE_BP, 1);
}

void Ledger::Remove(Validator& v)
{
    v.removed = true;
    m_barred.insert(v.id);
    m_unminted += v.earned; // the unpaid reward is never created; the bond stays whole
    v.earned = 0;
    v.recent = {};
    m_seals.erase(v.id);
}

Ledger::SealResult Ledger::AddSeal(int height, const uint256& block_hash, std::span<const unsigned char> public_key, std::span<const unsigned char> signature)
{
    if (height % CHECKPOINT_INTERVAL != 0 || height != m_active_height) return SealResult::NOT_CHECKPOINT;
    const Id id = KeyHash(public_key);
    if (std::find(m_active.begin(), m_active.end(), id) == m_active.end()) return SealResult::NOT_ACTIVE;
    Validator& v = m_validators.at(id);
    if (v.removed) return SealResult::NOT_ACTIVE;
    if (!mldsa44::Verify(signature, SealMessage(height, block_hash), public_key)) return SealResult::BAD_SIGNATURE;
    auto it = m_seals.find(id);
    if (it == m_seals.end()) {
        m_seals.emplace(id, block_hash);
        return SealResult::ACCEPTED;
    }
    if (it->second == block_hash) return SealResult::DUPLICATE;
    Remove(v);
    return SealResult::SIGNED_TWICE;
}

bool Ledger::ProveDoubleSeal(int seal_height, std::span<const unsigned char> public_key, const uint256& hash_a, std::span<const unsigned char> sig_a,
                             const uint256& hash_b, std::span<const unsigned char> sig_b, int height)
{
    auto it = m_validators.find(KeyHash(public_key));
    if (it == m_validators.end()) return false;
    Validator& v = it->second;
    if (v.removed || v.released || hash_a == hash_b || seal_height % CHECKPOINT_INTERVAL != 0) return false;
    if (height < seal_height || height > seal_height + RELEASE_BLOCKS) return false;
    if (!mldsa44::Verify(sig_a, SealMessage(seal_height, hash_a), public_key)) return false;
    if (!mldsa44::Verify(sig_b, SealMessage(seal_height, hash_b), public_key)) return false;
    Remove(v);
    return true;
}

std::optional<uint256> Ledger::Finalize(int height, const uint256& block_hash, CAmount reward, CAmount mined)
{
    if (height != m_active_height) {
        m_unminted += reward;
        return std::nullopt;
    }
    int64_t active_total = 0, signed_weight = 0;
    for (const Id& id : m_active) {
        Validator& v = m_validators.at(id);
        if (v.removed) continue;
        active_total += CountedWeight(id);
        auto s = m_seals.find(id);
        if (s != m_seals.end() && s->second == block_hash) {
            signed_weight += CountedWeight(id);
            ++v.signed_count;
        } else {
            ++v.missed_count;
        }
    }
    if (active_total == 0 || signed_weight * 3 < active_total * 2 || !Started(mined)) {
        m_unminted += reward;
        return std::nullopt;
    }
    m_final[height] = block_hash;
    reward += m_pot;
    m_pot = 0;

    // The reward goes to every ticket and bond of the signers, by weight.
    CAmount paid = 0;
    for (const auto& [id, hash] : m_seals) {
        if (hash != block_hash) continue;
        Validator& v = m_validators.at(id);
        if (v.removed) continue;
        const CAmount share = MulDiv(reward, CountedWeight(id), signed_weight);
        const CAmount own = MulDiv(share, BondWeight(v), RawWeight(v));
        const CAmount delegators = share - own;
        const CAmount commission = MulDiv(delegators, v.commission_bp, 10000);
        v.earned += own + commission;
        v.recent[0] += own + commission;
        paid += own + commission;
        if (v.delegated > 0) {
            arith_uint256 add{static_cast<uint64_t>(delegators - commission)};
            add <<= 64;
            add /= arith_uint256{static_cast<uint64_t>(v.delegated)};
            v.reward_per_weight += add;
            paid += delegators - commission;
        }
    }
    m_unminted += reward - paid; // rounding dust is not created either
    return block_hash;
}

std::optional<uint256> Ledger::FinalAt(int height) const
{
    auto it = m_final.find(height);
    if (it == m_final.end()) return std::nullopt;
    return it->second;
}

std::optional<std::pair<int, uint256>> Ledger::LastFinal() const
{
    if (m_final.empty()) return std::nullopt;
    return *m_final.rbegin();
}

const Validator* Ledger::GetValidator(const Id& id) const
{
    auto it = m_validators.find(id);
    return it == m_validators.end() ? nullptr : &it->second;
}

const Ticket* Ledger::GetTicket(const Id& id) const
{
    auto it = m_tickets.find(id);
    return it == m_tickets.end() ? nullptr : &it->second;
}

} // namespace gemfinal
