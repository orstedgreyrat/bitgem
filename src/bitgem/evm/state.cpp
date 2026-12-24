// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/evm/state.h>

#include <bitgem/evm/root.h>

#include <evmone_precompiles/keccak.hpp>

#include <algorithm>
#include <cassert>
#include <cstring>

namespace gemevm {

namespace {
const Code EMPTY_CODE;
bool IsZero(const bytes32& v) { return v == bytes32{}; }
} // namespace

bytes32 CodeHash(const Code& code)
{
    const auto h = ethash::keccak256(code.data(), code.size());
    bytes32 r;
    std::memcpy(r.bytes, h.bytes, 32);
    return r;
}

uint256 SlotLeaf(const bytes32& key, const bytes32& value)
{
    HashWriter h;
    h << std::array<unsigned char, 4>{'G', 'E', 'M', 's'} << std::span{key.bytes} << std::span{value.bytes};
    return h.GetHash();
}

uint256 StorageRoot(std::vector<std::pair<bytes32, bytes32>> slots)
{
    std::ranges::sort(slots, {}, &std::pair<bytes32, bytes32>::first);
    std::vector<uint256> leaves;
    leaves.reserve(slots.size());
    for (const auto& [k, v] : slots) leaves.push_back(SlotLeaf(k, v));
    return MerkleRoot(std::move(leaves));
}

uint256 AccountLeaf(const address& a, const Account& x, const uint256& storage_root)
{
    HashWriter h;
    if (x.closed) {
        h << std::array<unsigned char, 4>{'G', 'E', 'M', 'c'} << std::span{a.bytes};
        return h.GetHash();
    }
    h << std::array<unsigned char, 4>{'G', 'E', 'M', 'a'} << std::span{a.bytes} << x.balance << x.nonce << std::span{x.code_hash.bytes} << storage_root;
    return h.GetHash();
}

const Account* State::Find(const address& a) const
{
    const auto it = m_accounts.find(a);
    return it == m_accounts.end() ? nullptr : &it->second;
}

CAmount State::Balance(const address& a) const { const auto* x = Find(a); return x ? x->balance : 0; }
uint64_t State::Nonce(const address& a) const { const auto* x = Find(a); return x ? x->nonce : 0; }
const Code& State::CodeOf(const address& a) const { const auto* x = Find(a); return x ? x->code : EMPTY_CODE; }

bytes32 State::Storage(const address& a, const bytes32& key) const
{
    const auto it = m_slots.find(a);
    if (it == m_slots.end()) return {};
    const auto s = it->second.find(key);
    return s == it->second.end() ? bytes32{} : s->second;
}

void State::Remember(const address& a)
{
    m_dirty.insert(a);
    if (!m_in_block || m_block_accounts.contains(a)) return;
    const auto* x = Find(a);
    m_block_accounts.emplace(a, x ? std::optional<Account>{*x} : std::nullopt);
}

void State::RememberSlot(const address& a, const bytes32& key)
{
    m_dirty.insert(a);
    if (m_in_block) m_block_slots.try_emplace({a, key}, Storage(a, key));
}

Account& State::Get(const address& a)
{
    Remember(a);
    auto [it, made] = m_accounts.try_emplace(a);
    if (made) {
        it->second.code_hash = CodeHash({});
        m_bytes += ACCOUNT_BYTES;
        m_journal.emplace_back(Created{a});
    }
    return it->second;
}

void State::Touch(const address& a) { Get(a); }

void State::AddBalance(const address& a, CAmount v)
{
    assert(v >= 0 && MoneyRange(v));
    auto& x = Get(a);
    m_journal.emplace_back(BalanceWas{a, x.balance});
    x.balance += v;
}

bool State::SubBalance(const address& a, CAmount v)
{
    assert(v >= 0);
    if (Balance(a) < v) return false;
    if (v == 0) return true;
    auto& x = Get(a);
    m_journal.emplace_back(BalanceWas{a, x.balance});
    x.balance -= v;
    return true;
}

void State::SetNonce(const address& a, uint64_t n)
{
    auto& x = Get(a);
    m_journal.emplace_back(NonceWas{a, x.nonce});
    x.nonce = n;
}

void State::SetCode(const address& a, Code code)
{
    auto& x = Get(a);
    m_journal.emplace_back(CodeWas{a, x.code, x.code_hash});
    m_bytes -= x.code.size();
    m_bytes += code.size();
    x.code_hash = CodeHash(code);
    x.code = std::move(code);
}

void State::PutSlot(const address& a, const bytes32& key, const bytes32& value)
{
    RememberSlot(a, key);
    auto& slots = m_slots[a];
    auto it = slots.find(key);
    const bool had = it != slots.end();
    if (IsZero(value)) {
        if (had) {
            slots.erase(it);
            m_bytes -= SLOT_BYTES;
            if (slots.empty()) m_slots.erase(a);
        }
    } else if (had) {
        it->second = value;
    } else {
        slots.emplace(key, value);
        m_bytes += SLOT_BYTES;
    }
}

void State::SetStorage(const address& a, const bytes32& key, const bytes32& value)
{
    const auto was = Storage(a, key);
    auto& orig = m_original[a];
    orig.try_emplace(key, was);
    if (was == value) return;
    Get(a);
    m_journal.emplace_back(SlotWas{a, key, was});
    PutSlot(a, key, value);
}

void State::Close(const address& a)
{
    const auto* x = Find(a);
    assert(x && !x->closed && x->balance == 0 && !HasStorage(a));
    Remember(a);
    m_journal.emplace_back(AccountWas{a, *x});
    m_bytes -= ACCOUNT_BYTES + x->code.size();
    m_bytes += CLOSED_BYTES;
    Account closed;
    closed.closed = true;
    m_accounts[a] = std::move(closed);
}

void State::AddDestruct(const address& a)
{
    m_destructs.push_back(a);
    m_journal.emplace_back(DestructAdded{});
}

void State::AddDeposits(CAmount v)
{
    m_journal.emplace_back(DepositsWere{m_deposits});
    m_deposits += v;
    assert(m_deposits >= 0);
}

void State::BeginTransaction()
{
    m_original.clear();
    m_warm.clear();
    m_warm_slots.clear();
    m_transient.clear();
    m_logs.clear();
    m_withdrawals.clear();
    m_destructs.clear();
    m_journal.clear();
}

bytes32 State::Original(const address& a, const bytes32& key) const
{
    const auto it = m_original.find(a);
    if (it != m_original.end()) {
        const auto s = it->second.find(key);
        if (s != it->second.end()) return s->second;
    }
    return Storage(a, key);
}

bool State::Warm(const address& a)
{
    if (!m_warm.insert(a).second) return true;
    m_journal.emplace_back(Warmed{a});
    return false;
}

bool State::WarmSlot(const address& a, const bytes32& key)
{
    if (!m_warm_slots[a].insert(key).second) return true;
    m_journal.emplace_back(WarmedSlot{a, key});
    return false;
}

bytes32 State::Transient(const address& a, const bytes32& key) const
{
    const auto it = m_transient.find(a);
    if (it == m_transient.end()) return {};
    const auto s = it->second.find(key);
    return s == it->second.end() ? bytes32{} : s->second;
}

void State::SetTransient(const address& a, const bytes32& key, const bytes32& value)
{
    m_journal.emplace_back(TransientWas{a, key, Transient(a, key)});
    m_transient[a][key] = value;
}

void State::AddLog(Log log)
{
    m_logs.push_back(std::move(log));
    m_journal.emplace_back(LogAdded{});
}

void State::AddWithdrawal(const Withdrawal& w)
{
    m_withdrawals.push_back(w);
    m_journal.emplace_back(WithdrawalAdded{});
}

void State::BeginBlock()
{
    assert(!m_in_block);
    m_in_block = true;
    m_block_accounts.clear();
    m_block_slots.clear();
    m_block_deposits = m_deposits;
    m_block_bytes = m_bytes;
}

BlockUndo State::EndBlock()
{
    assert(m_in_block);
    m_in_block = false;
    BlockUndo u;
    u.deposits = m_block_deposits;
    u.bytes = m_block_bytes;
    for (auto& [a, x] : m_block_accounts) u.accounts.emplace_back(a, std::move(x));
    for (const auto& [k, v] : m_block_slots) u.slots.emplace_back(k.first, k.second, v);
    m_block_accounts.clear();
    m_block_slots.clear();
    return u;
}

void State::Undo(const BlockUndo& undo)
{
    assert(!m_in_block);
    m_journal.clear();
    for (const auto& [a, key, v] : undo.slots) PutSlot(a, key, v);
    for (const auto& [a, x] : undo.accounts) {
        m_dirty.insert(a);
        if (x) m_accounts[a] = *x;
        else m_accounts.erase(a);
    }
    m_deposits = undo.deposits;
    m_bytes = undo.bytes;
}

void State::Load(const address& a, Account account)
{
    account.code_hash = account.closed ? bytes32{} : CodeHash(account.code);
    m_bytes += account.closed ? CLOSED_BYTES : ACCOUNT_BYTES + account.code.size();
    m_accounts[a] = std::move(account);
    m_dirty.insert(a);
}

void State::LoadSlot(const address& a, const bytes32& key, const bytes32& value)
{
    if (value == bytes32{}) return;
    if (m_slots[a].emplace(key, value).second) m_bytes += SLOT_BYTES;
    m_dirty.insert(a);
}

uint256 State::Root()
{
    for (const auto& a : m_dirty) {
        const auto* x = Find(a);
        if (!x) {
            m_leaves.erase(a);
            continue;
        }
        std::vector<std::pair<bytes32, bytes32>> slots;
        if (const auto it = m_slots.find(a); it != m_slots.end()) slots.assign(it->second.begin(), it->second.end());
        m_leaves[a] = AccountLeaf(a, *x, StorageRoot(std::move(slots)));
    }
    m_dirty.clear();
    std::vector<uint256> leaves;
    leaves.reserve(m_leaves.size());
    for (const auto& [a, leaf] : m_leaves) leaves.push_back(leaf);
    return StateRoot(m_deposits, MerkleRoot(std::move(leaves)));
}

void State::Revert(size_t snapshot)
{
    while (m_journal.size() > snapshot) {
        auto change = std::move(m_journal.back());
        m_journal.pop_back();
        std::visit([&](auto& c) {
            using T = std::decay_t<decltype(c)>;
            if constexpr (!std::is_same_v<T, LogAdded> && !std::is_same_v<T, WithdrawalAdded> && !std::is_same_v<T, DepositsWere> && !std::is_same_v<T, DestructAdded>) m_dirty.insert(c.a);
            if constexpr (std::is_same_v<T, Created>) {
                auto it = m_accounts.find(c.a);
                m_bytes -= ACCOUNT_BYTES + it->second.code.size();
                m_accounts.erase(it);
            } else if constexpr (std::is_same_v<T, BalanceWas>) {
                m_accounts.at(c.a).balance = c.v;
            } else if constexpr (std::is_same_v<T, NonceWas>) {
                m_accounts.at(c.a).nonce = c.v;
            } else if constexpr (std::is_same_v<T, CodeWas>) {
                auto& x = m_accounts.at(c.a);
                m_bytes -= x.code.size();
                m_bytes += c.code.size();
                x.code = std::move(c.code);
                x.code_hash = c.hash;
            } else if constexpr (std::is_same_v<T, SlotWas>) {
                PutSlot(c.a, c.key, c.v);
            } else if constexpr (std::is_same_v<T, DepositsWere>) {
                m_deposits = c.v;
            } else if constexpr (std::is_same_v<T, Warmed>) {
                m_warm.erase(c.a);
            } else if constexpr (std::is_same_v<T, WarmedSlot>) {
                m_warm_slots[c.a].erase(c.key);
            } else if constexpr (std::is_same_v<T, TransientWas>) {
                m_transient[c.a][c.key] = c.v;
            } else if constexpr (std::is_same_v<T, LogAdded>) {
                m_logs.pop_back();
            } else if constexpr (std::is_same_v<T, WithdrawalAdded>) {
                m_withdrawals.pop_back();
            } else if constexpr (std::is_same_v<T, DestructAdded>) {
                m_destructs.pop_back();
            } else if constexpr (std::is_same_v<T, AccountWas>) {
                m_bytes -= CLOSED_BYTES;
                m_bytes += ACCOUNT_BYTES + c.x.code.size();
                m_accounts[c.a] = std::move(c.x);
            }
        }, change);
    }
}

} // namespace gemevm
