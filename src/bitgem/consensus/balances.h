// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CONSENSUS_BALANCES_H
#define BITGEM_CONSENSUS_BALANCES_H

#include <bitgem/finality/finality.h>
#include <primitives/transaction.h>
#include <script/script.h>
#include <uint256.h>
#include <util/fs.h>

#include <cstdint>
#include <functional>
#include <optional>
#include <span>
#include <vector>

class CCoinsViewCursor;
class Coin;
namespace Consensus { struct Params; }

/**
 * The monthly balance list (docs/CONTRACTS.md section 5.2, whitepaper section 7).
 *
 * Every Params::nBalanceListInterval blocks (8,640, about 30 days) the state of
 * the chain is fixed in a list: every unspent coin and the finality ledger
 * (tickets and validators), as they are after the block at height
 * k * interval - 1, the base of the list. The next block, at height
 * k * interval, must carry the commitment to that state in its coinbase: an
 * OP_RETURN output with "GEMB" and 32 bytes. A block without the right
 * commitment is invalid, so every node computes the same state.
 *
 * Each node saves the list by itself in <datadir>/balances, keeps the newest
 * list that is at least Params::nKeepBlocks (105,120, one year) deep and all
 * newer ones, and the blocks from that list on. A new node takes such a list
 * from any node, checks it against the commitment in the block after its base,
 * and checks every block after it.
 */
namespace gembal {

/** The four bytes that start the commitment. */
inline constexpr unsigned char TAG[4]{'G', 'E', 'M', 'B'};

/** Whether the block at this height must carry a commitment. */
bool HasCommitment(int height, const Consensus::Params& params);
/** Whether the state after the block at this height is a list. */
bool IsBase(int height, const Consensus::Params& params);
/** The newest base whose list a node keeps when the tip is at this height (-1: none yet). */
int KeepFrom(int tip_height, const Consensus::Params& params);

/** The commitment to a state: the hash of its coins and of its ledger. */
uint256 Commitment(const uint256& coins_hash, const gemfinal::Ledger& ledger);
/** The coinbase output that carries it. */
CScript CommitmentScript(const uint256& commitment);
/** The commitment in a coinbase, if there is one (the last if there are several). */
std::optional<uint256> FindCommitment(const CTransaction& coinbase);

/** What a list file holds besides its coins. */
struct ListInfo {
    uint256 base_hash;
    int base_height{-1};
    uint64_t coins{0};
    uint256 coins_hash;
    gemfinal::Ledger ledger;
    uint256 commitment;
    /**
     * The account state of the contracts after the base (gemevm::SaveState). It is not in the
     * commitment: the header of the base carries its root (hashStateRoot).
     */
    std::vector<unsigned char> accounts;
};

/**
 * Read every coin of the cursor and hash them, in the order of the cursor
 * (the order of the coins database, the same on every node). With a path, the
 * list is also written to that file (first to a .tmp file, then renamed).
 */
std::optional<ListInfo> HashAndWrite(CCoinsViewCursor& cursor, const uint256& base_hash, int base_height, const gemfinal::Ledger& ledger, std::span<const unsigned char> accounts, const fs::path* path);

/** The file of a list in a folder. */
fs::path ListPath(const fs::path& dir, int base_height, const uint256& base_hash);

/** Read a list file and check it: the coins are given one by one to `coin`. */
std::optional<ListInfo> ReadList(const fs::path& path, const std::function<bool(const COutPoint&, const Coin&)>& coin);

} // namespace gembal

#endif // BITGEM_CONSENSUS_BALANCES_H
