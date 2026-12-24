// Copyright (c) 2009-2010 Satoshi Nakamoto
// Copyright (c) 2009-present The Bitcoin Core developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or http://www.opensource.org/licenses/mit-license.php.

#include <pow.h>

#include <arith_uint256.h>
#include <chain.h>
#include <primitives/block.h>
#include <uint256.h>
#include <util/check.h>

#include <algorithm>
#include <array>
#include <utility>

/** The targets allowed right after a block: half to double, up to the limit. */
static std::pair<arith_uint256, arith_uint256> TargetRangeAfter(uint32_t nbits, const arith_uint256& pow_limit)
{
    const arith_uint256 last{arith_uint256{}.SetCompact(nbits)};
    const arith_uint256 highest{last > arith_uint256{pow_limit >> 1} ? pow_limit : arith_uint256{last << 1}};
    const arith_uint256 lowest{std::min(std::max(arith_uint256{last >> 1}, arith_uint256{1}), highest)};
    return {lowest, highest};
}

unsigned int GetNextWorkRequired(const CBlockIndex* pindexLast, const CBlockHeader*, const Consensus::Params& params)
{
    assert(pindexLast != nullptr);
    const arith_uint256 pow_limit{UintToArith256(params.powLimit)};

    if (params.fPowNoRetargeting) return pindexLast->nBits;

    // Linearly weighted moving average (LWMA-1 by zawy12): the mean target of
    // the window, scaled by how long its blocks took. The newest block counts
    // most. The window is shorter near the start of the chain.
    const int64_t window{std::min<int64_t>(DIFFICULTY_WINDOW, pindexLast->nHeight)};
    if (window == 0) return pow_limit.GetCompact();

    std::array<const CBlockIndex*, DIFFICULTY_WINDOW> blocks;
    const CBlockIndex* pindex{pindexLast};
    for (int64_t i{window}; i > 0; --i) {
        blocks[i - 1] = pindex;
        pindex = pindex->pprev;
        assert(pindex);
    }

    const int64_t spacing{params.SpacingAt(pindexLast->nHeight + 1)};
    arith_uint256 mean_target{0};
    int64_t weighted_time{0};
    int64_t previous_time{pindex->GetBlockTime()};
    for (int64_t i{1}; i <= window; ++i) {
        const CBlockIndex& block{*blocks[i - 1]};
        // Timestamps may go backwards a little. Count such a block as one second.
        const int64_t time{std::max(block.GetBlockTime(), previous_time + 1)};
        weighted_time += i * std::min(time - previous_time, 6 * spacing);
        previous_time = time;
        mean_target += arith_uint256{}.SetCompact(block.nBits) / arith_uint256{static_cast<uint64_t>(window)};
    }
    // Divide first: the product of a large target and the time would overflow.
    const int64_t expected_time{spacing * window * (window + 1) / 2};
    arith_uint256 next{mean_target / arith_uint256{static_cast<uint64_t>(expected_time)}};
    next *= static_cast<uint32_t>(weighted_time);

    const auto [lowest, highest]{TargetRangeAfter(pindexLast->nBits, pow_limit)};
    return std::clamp(next, lowest, highest).GetCompact();
}

bool PermittedDifficultyTransition(const Consensus::Params& params, int64_t height, uint32_t old_nbits, uint32_t new_nbits)
{
    if (params.fPowNoRetargeting) return true;

    const arith_uint256 pow_limit{UintToArith256(params.powLimit)};
    const auto [lowest, highest]{TargetRangeAfter(old_nbits, pow_limit)};
    // Round like a block does, then compare.
    const arith_uint256 observed{arith_uint256{}.SetCompact(new_nbits)};
    return observed >= arith_uint256{}.SetCompact(lowest.GetCompact()) &&
           observed <= arith_uint256{}.SetCompact(highest.GetCompact());
}

// Bypasses the actual proof of work check during fuzz testing with a simplified validation checking whether
// the most significant bit of the last byte of the hash is set.
bool CheckProofOfWork(uint256 hash, unsigned int nBits, const Consensus::Params& params)
{
    if (EnableFuzzDeterminism()) return (hash.data()[31] & 0x80) == 0;
    return CheckProofOfWorkImpl(hash, nBits, params);
}

std::optional<arith_uint256> DeriveTarget(unsigned int nBits, const uint256 pow_limit)
{
    bool fNegative;
    bool fOverflow;
    arith_uint256 bnTarget;

    bnTarget.SetCompact(nBits, &fNegative, &fOverflow);

    // Check range
    if (fNegative || bnTarget == 0 || fOverflow || bnTarget > UintToArith256(pow_limit))
        return {};

    return bnTarget;
}

bool CheckProofOfWorkImpl(uint256 hash, unsigned int nBits, const Consensus::Params& params)
{
    auto bnTarget{DeriveTarget(nBits, params.powLimit)};
    if (!bnTarget) return false;

    // Check proof of work matches claimed amount
    if (UintToArith256(hash) > bnTarget)
        return false;

    return true;
}
