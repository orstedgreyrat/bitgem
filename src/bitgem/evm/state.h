// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_EVM_STATE_H
#define BITGEM_EVM_STATE_H

#include <consensus/amount.h>
#include <uint256.h>

#include <evmc/evmc.hpp>

#include <cstdint>
#include <map>
#include <optional>
#include <set>
#include <unordered_map>
#include <unordered_set>
#include <variant>
#include <vector>

/**
 * The account state of Bitgem's smart contracts (docs/CONTRACTS.md, section 3).
 *
 * Accounts hold GEM in ors, a nonce, contract code and 32-byte storage slots.
 * Every change goes through a journal, so a failed call can be undone to any
 * earlier snapshot. The storage deposit (section 5.1) is counted from the
 * size the state takes, see Bytes().
 */
namespace gemevm {

using evmc::address;
using evmc::bytes32;
using Code = evmc::bytes;

/** Storage deposit: 10,000 ors for each byte the state keeps (CONTRACTS.md 5.1). */
inline constexpr CAmount DEPOSIT_PER_BYTE{10'000};
/** What an account entry counts for the deposit. */
inline constexpr uint64_t ACCOUNT_BYTES{100};
/** What one storage slot that is not zero counts: its key and its value. */
inline constexpr uint64_t SLOT_BYTES{64};
/** What a closed address still counts: it is kept so that no code can ever appear there again. */
inline constexpr uint64_t CLOSED_BYTES{32};

struct Account {
    CAmount balance{0};
    uint64_t nonce{0};
    Code code;
    bytes32 code_hash{};
    /** A contract that deleted itself: no GEM, no code, no storage, and never anything again. */
    bool closed{false};
};

/** GEM that leave the account state for a plain GEM output (section 3.2). */
struct Withdrawal {
    uint8_t witness_version{0};
    bytes32 program{};
    CAmount value{0};
    bool operator==(const Withdrawal&) const = default;
};

struct Log {
    address addr{};
    std::vector<uint8_t> data;
    std::vector<bytes32> topics;
};

/**
 * What a block changed, as the values before it: the undo of the block, kept on disk so
 * that a reorganization can take the block away again. An account that did not exist has
 * no value.
 */
struct BlockUndo {
    std::vector<std::pair<address, std::optional<Account>>> accounts;
    std::vector<std::tuple<address, bytes32, bytes32>> slots;
    CAmount deposits{0};
    uint64_t bytes{0};
};

class State
{
public:
    const Account* Find(const address& a) const;
    bool Exists(const address& a) const { return Find(a) != nullptr; }
    CAmount Balance(const address& a) const;
    uint64_t Nonce(const address& a) const;
    const Code& CodeOf(const address& a) const;
    bytes32 Storage(const address& a, const bytes32& key) const;
    bool Closed(const address& a) const { const auto* x = Find(a); return x && x->closed; }
    bool HasStorage(const address& a) const { return m_slots.contains(a); }

    /** Make the account if it does not exist yet. */
    void Touch(const address& a);
    void AddBalance(const address& a, CAmount v);
    /** False, and nothing changes, if the balance is too small. */
    [[nodiscard]] bool SubBalance(const address& a, CAmount v);
    void SetNonce(const address& a, uint64_t n);
    void SetCode(const address& a, Code code);
    void SetStorage(const address& a, const bytes32& key, const bytes32& value);
    /** Delete a contract that has no GEM and no storage left; its address stays closed. */
    void Close(const address& a);

    /** Locked storage deposits of all accounts together. */
    CAmount Deposits() const { return m_deposits; }
    void AddDeposits(CAmount v);

    /** Bytes the state keeps, for the storage deposit. */
    uint64_t Bytes() const { return m_bytes; }

    // What only lasts for one transaction: warm addresses and slots (EIP-2929),
    // transient storage (EIP-1153), the value of each slot when it started,
    // its logs and its withdrawals.
    void BeginTransaction();
    bytes32 Original(const address& a, const bytes32& key) const;
    bool Warm(const address& a);
    bool WarmSlot(const address& a, const bytes32& key);
    bytes32 Transient(const address& a, const bytes32& key) const;
    void SetTransient(const address& a, const bytes32& key, const bytes32& value);
    void AddLog(Log log);
    void AddWithdrawal(const Withdrawal& w);
    /** A contract asked to delete itself (SELFDESTRUCT); it happens when its call has worked. */
    void AddDestruct(const address& a);
    const std::vector<address>& Destructs() const { return m_destructs; }
    const std::vector<Log>& Logs() const { return m_logs; }
    const std::vector<Withdrawal>& Withdrawals() const { return m_withdrawals; }

    size_t Snapshot() const { return m_journal.size(); }
    void Revert(size_t snapshot);

    /** Start recording the values before a block (see BlockUndo). */
    void BeginBlock();
    /** Stop recording and give the values before the block. */
    BlockUndo EndBlock();
    bool InBlock() const { return m_in_block; }
    /** Put back the values before a block. */
    void Undo(const BlockUndo& undo);
    /** Put an account or a slot as it is read from disk. */
    void Load(const address& a, Account account);
    void LoadSlot(const address& a, const bytes32& key, const bytes32& value);
    void LoadTotals(CAmount deposits) { m_deposits = deposits; }

    /**
     * The root of the whole account state (bitgem/evm/root.h). Only the accounts changed
     * since the last call are hashed again.
     */
    uint256 Root();

    /** All accounts, for tests and later for saving. */
    const std::unordered_map<address, Account>& Accounts() const { return m_accounts; }
    const std::unordered_map<address, std::unordered_map<bytes32, bytes32>>& Slots() const { return m_slots; }

private:
    struct Created { address a; };
    struct BalanceWas { address a; CAmount v; };
    struct NonceWas { address a; uint64_t v; };
    struct CodeWas { address a; Code code; bytes32 hash; };
    struct SlotWas { address a; bytes32 key; bytes32 v; };
    struct DepositsWere { CAmount v; };
    struct Warmed { address a; };
    struct WarmedSlot { address a; bytes32 key; };
    struct TransientWas { address a; bytes32 key; bytes32 v; };
    struct LogAdded {};
    struct WithdrawalAdded {};
    struct DestructAdded {};
    struct AccountWas { address a; Account x; };
    using Change = std::variant<Created, BalanceWas, NonceWas, CodeWas, SlotWas, DepositsWere, Warmed, WarmedSlot, TransientWas, LogAdded, WithdrawalAdded, DestructAdded, AccountWas>;

    Account& Get(const address& a);
    void Remember(const address& a);
    void RememberSlot(const address& a, const bytes32& key);
    void PutSlot(const address& a, const bytes32& key, const bytes32& value);

    std::unordered_map<address, Account> m_accounts;
    std::unordered_map<address, std::unordered_map<bytes32, bytes32>> m_slots;
    CAmount m_deposits{0};
    uint64_t m_bytes{0};

    std::unordered_map<address, std::unordered_map<bytes32, bytes32>> m_original;
    std::unordered_set<address> m_warm;
    std::unordered_map<address, std::unordered_set<bytes32>> m_warm_slots;
    std::unordered_map<address, std::unordered_map<bytes32, bytes32>> m_transient;
    std::vector<Log> m_logs;
    std::vector<Withdrawal> m_withdrawals;
    std::vector<address> m_destructs;

    std::vector<Change> m_journal;

    bool m_in_block{false};
    std::map<address, std::optional<Account>> m_block_accounts;
    std::map<std::pair<address, bytes32>, bytes32> m_block_slots;
    CAmount m_block_deposits{0};
    uint64_t m_block_bytes{0};

    std::set<address> m_dirty;
    std::map<address, uint256> m_leaves;
};

/** Keccak-256 of contract code, as Ethereum's EXTCODEHASH. */
bytes32 CodeHash(const Code& code);

// The leaves of the state root (bitgem/evm/root.h).
uint256 SlotLeaf(const bytes32& key, const bytes32& value);
/** Slots in any order; they are sorted by key. */
uint256 StorageRoot(std::vector<std::pair<bytes32, bytes32>> slots);
uint256 AccountLeaf(const address& a, const Account& account, const uint256& storage_root);

} // namespace gemevm

#endif // BITGEM_EVM_STATE_H
