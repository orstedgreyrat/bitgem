// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_EVM_STORE_H
#define BITGEM_EVM_STORE_H

#include <bitgem/evm/executor.h>
#include <bitgem/finality/finality.h>
#include <bitgem/evm/state.h>
#include <dbwrapper.h>
#include <sync.h>
#include <uint256.h>

#include <memory>
#include <optional>

/**
 * The account state of the node, in memory and on disk (<datadir>/accounts).
 *
 * The state always belongs to one block, `best`. Each block that changes it writes, in one
 * synced batch, the new values and the undo of the block (the values before it), so that the
 * state on disk is never behind the coins on disk, and a reorganization can take blocks away
 * again. The undo of the newest UNDO_KEEP blocks is kept, and of every block whose coins may not
 * be on disk yet: after a crash the state goes back to the coins (Align), also when the block
 * index lost those blocks, as each undo names the block before.
 */
class CBlock;
class CBlockIndex;
class CCoinsViewCache;
namespace Consensus { struct Params; }

namespace gemevm {

/**
 * What the calls of the block after `prev` see of the chain (bitgem/evm/executor.h). Their time
 * (TIMESTAMP) is the median time of the blocks before, not the block's own time: miners change
 * that while they mine, and the state root must not change with it.
 */
Block ContractBlock(const CBlockIndex* prev, const Consensus::Params& params);

inline constexpr int UNDO_KEEP{2016};
/** Receipts of calls are kept for about a year of blocks, as long as the blocks themselves. */
inline constexpr int RECEIPT_KEEP{105'120};

/** What a call in a block did, for the RPC (getcallreceipt). Not part of consensus. */
struct CallReceipt {
    uint256 txid;
    uint256 block;
    int height{0};
    address sender{};
    address to{};
    CAmount gem_in{0};
    CAmount value{0};
    Receipt receipt;
};

struct Accounts {
    State state;
    uint256 best;
    int height{0}; //!< of block `best`
    /** The height of the coins on disk (Chainstate::FlushStateToDisk); undo above it is kept. */
    int coins_height{0};
    std::unique_ptr<CDBWrapper> db;
    /** The node (its chainstate manager) the state belongs to; a second chainstate of the same node shares it. */
    const void* owner{nullptr};

    /** Open the database and read the whole state into memory. */
    void Open(const fs::path& path, bool in_memory, bool wipe);
    /** Save what the block at this height changed (the state already holds it). */
    void WriteBlock(const uint256& hash, int height, const uint256& prev, const BlockUndo& undo, const std::vector<CallReceipt>& receipts = {});
    /** The receipt of a call in a block of the current chain. */
    std::optional<CallReceipt> ReadReceipt(const uint256& txid) const;
    /** Take the block `best` away again. False if its undo is gone. */
    [[nodiscard]] bool UndoBlock();
    /**
     * Take blocks away until the state is that of the block `hash` at `height` (the coins on
     * disk). False if that cannot be done; a state ahead of the genesis block is then emptied.
     */
    [[nodiscard]] bool Align(const uint256& hash, int height, const uint256& genesis);
    /** Replace the whole state, for a node that starts from a balance list. */
    void Replace(State state, const uint256& block, int height);

private:
    void WriteValues(CDBBatch& batch, const BlockUndo& undo);
};

/** The whole state as bytes, for the balance list (bitgem/consensus/balances.h), and back. */
std::vector<unsigned char> SaveState(const State& state);
std::optional<State> LoadState(std::span<const unsigned char> bytes);

/** The node's account state. Guarded by cs_main. */
Accounts& NodeAccounts();

/**
 * Run the calls of the block's transactions, put in its settlement and the state root, and
 * leave the state as it was. An error if a call is not valid. For tests and tools; the miner
 * leaves bad calls out instead (node/miner.cpp).
 */
std::string FillBlock(Accounts& accounts, CBlock& block, const CBlockIndex* prev, const CCoinsViewCache& coins, const Consensus::Params& params, const std::vector<std::pair<gemfinal::Owner, CAmount>>& payouts = {});

} // namespace gemevm

#endif // BITGEM_EVM_STORE_H
