// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CONSENSUS_BLOCKSIZE_H
#define BITGEM_CONSENSUS_BLOCKSIZE_H

#include <cstdint>

class CBlockIndex;
namespace Consensus { struct Params; }

/**
 * The growing block size limit (docs/DESIGN.md section 5, "The growing limit").
 *
 * The limit counts every byte of a block, signatures included. It starts at
 * Params::nBlockSizeStart (2,000,000 bytes). At the end of every period of
 * Params::nBlockSizePeriod blocks (25,920, about 90 days), nodes count the
 * blocks of that period that are larger than 80% of the period's limit. If
 * more than half of them are, the limit of the next period is 10% higher.
 * It never falls and never passes Params::nBlockSizeMax (8,000,000 bytes).
 * Integers only, so every node gets the same result.
 *
 * The size of each block is kept in CBlockIndex::nSize when its data arrives.
 * A block whose size is not known (0) does not count as full.
 */
namespace gemsize {

/** The limit of the block after pindex_prev (nullptr: the genesis block). */
uint64_t Limit(const CBlockIndex* pindex_prev, const Consensus::Params& params);

/** The limit of the next period, from the limit and the number of full blocks of this one. */
uint64_t Next(uint64_t limit, int64_t full, const Consensus::Params& params);

} // namespace gemsize

#endif // BITGEM_CONSENSUS_BLOCKSIZE_H
