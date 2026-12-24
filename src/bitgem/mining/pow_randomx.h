// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_POW_RANDOMX_H
#define BITGEM_POW_RANDOMX_H

#include <consensus/params.h>
#include <uint256.h>

#include <atomic>
#include <cstdint>
#include <functional>
#include <span>

class CBlockHeader;

/**
 * Proof of work of Bitgem.
 *
 * A miner runs RandomX over the first 112 bytes of the header and stores the
 * result in hashRandomX. What must be below the target is the commitment:
 * Blake2b(first 112 bytes || hashRandomX).
 *
 * This gives two levels of checking:
 *  - the commitment alone takes microseconds. It shows that somebody did at
 *    least that much Blake2b work, which filters out junk headers;
 *  - recomputing hashRandomX takes milliseconds and proves the RandomX work.
 *    No header enters the block index without it.
 *
 * The RandomX key depends only on the header's own timestamp, so a header can
 * be checked without knowing the chain before it.
 */

/** Headers whose time falls in the same span share one RandomX key. */
inline constexpr int64_t RANDOMX_KEY_SPAN{7 * 24 * 60 * 60};

/** RandomX key for a block with this timestamp. */
uint256 GetRandomXKey(uint32_t block_time);

/** RandomX of the first 112 bytes of the header (light mode, 256 MiB). */
uint256 ComputeRandomXHash(const CBlockHeader& header);

/** The value that is compared with the target. */
uint256 GetPowCommitment(const CBlockHeader& header);

/** Cheap check only. Enough for data this node has already verified. */
bool CheckHeaderCommitment(const CBlockHeader& header, const Consensus::Params& params);

/** Full check, including hashRandomX. Recently verified headers are remembered. */
bool CheckHeaderProofOfWork(const CBlockHeader& header, const Consensus::Params& params);

/**
 * Fully check many headers on several threads, so that checking them one by
 * one afterwards is instant. Stops early at an invalid header.
 */
void PrecheckHeadersProofOfWork(std::span<const CBlockHeader* const> headers, const Consensus::Params& params);

/**
 * Look for a nonce, starting from header.nNonce, with one thread in light mode.
 * Fills in nNonce and hashRandomX. max_tries is reduced by the tries made.
 * @returns whether a valid proof of work was found.
 */
bool FindProofOfWork(CBlockHeader& header, const Consensus::Params& params, uint64_t& max_tries, const std::function<bool()>& interrupted, uint32_t step = 1);

/**
 * Look for a nonce, starting from header.nNonce, with RandomX fast mode: one
 * 2 GiB dataset shared by several threads, much faster than light mode. Uses
 * light mode when that memory is not available. Fills in nNonce and
 * hashRandomX, and checks the result in light mode before returning.
 * @param[out] hashes  if not null, counts the hashes while they are computed
 * @returns whether a valid proof of work was found.
 */
bool FindProofOfWorkFast(CBlockHeader& header, const Consensus::Params& params, int threads, const std::function<bool()>& interrupted, std::atomic<uint64_t>* hashes = nullptr);

#endif // BITGEM_POW_RANDOMX_H
