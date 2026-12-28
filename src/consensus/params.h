// Copyright (c) 2009-2010 Satoshi Nakamoto
// Copyright (c) 2009-present The Bitcoin Core developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or http://www.opensource.org/licenses/mit-license.php.

#ifndef BITCOIN_CONSENSUS_PARAMS_H
#define BITCOIN_CONSENSUS_PARAMS_H

#include <script/verify_flags.h>
#include <uint256.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdint>
#include <limits>
#include <consensus/consensus.h>
#include <map>
#include <vector>

namespace Consensus {

/**
 * A buried deployment is one where the height of the activation has been hardcoded into
 * the client implementation long after the consensus change has activated. See BIP 90.
 * Consensus changes for which the new rules are enforced from genesis are not listed here.
 */
enum BuriedDeployment : int16_t {
    // buried deployments get negative values to avoid overlap with DeploymentPos
    DEPLOYMENT_HEIGHTINCB = std::numeric_limits<int16_t>::min(),
    DEPLOYMENT_CLTV,
    DEPLOYMENT_DERSIG,
    DEPLOYMENT_CSV,
    // SCRIPT_VERIFY_WITNESS is enforced from genesis, but the check for downloading
    // missing witness data is not. BIP 147 also relies on hardcoded activation height.
    DEPLOYMENT_SEGWIT,
};
constexpr bool ValidDeployment(BuriedDeployment dep) { return dep <= DEPLOYMENT_SEGWIT; }

enum DeploymentPos : uint16_t {
    DEPLOYMENT_TESTDUMMY,
    // NOTE: Also add new deployments to VersionBitsDeploymentInfo in deploymentinfo.cpp
    // Removing an entry may require bumping MinBIP9WarningHeight.
    MAX_VERSION_BITS_DEPLOYMENTS
};
constexpr bool ValidDeployment(DeploymentPos dep) { return dep < MAX_VERSION_BITS_DEPLOYMENTS; }

/**
 * Struct for each individual consensus rule change using BIP9.
 */
struct BIP9Deployment {
    /** Bit position to select the particular bit in nVersion. */
    int bit{28};
    /** Start MedianTime for version bits miner confirmation. Can be a date in the past */
    int64_t nStartTime{NEVER_ACTIVE};
    /** Timeout/expiry MedianTime for the deployment attempt. */
    int64_t nTimeout{NEVER_ACTIVE};
    /** If lock in occurs, delay activation until at least this block
     *  height.  Note that activation will only occur on a retarget
     *  boundary.
     */
    int min_activation_height{0};
    /** Period of blocks to check signalling in (usually retarget period, ie params.DifficultyAdjustmentInterval()) */
    uint32_t period{4032};
    /**
     * Minimum blocks including miner confirmation of the total of 4032 blocks in a retargeting period,
     * which is also used for BIP9 deployments.
     * Examples: 3831 for 95%, 3024 for testchains.
     */
    uint32_t threshold{3831};

    /** Constant for nTimeout very far in the future. */
    static constexpr int64_t NO_TIMEOUT = std::numeric_limits<int64_t>::max();

    /** Special value for nStartTime indicating that the deployment is always active.
     *  This is useful for testing, as it means tests don't need to deal with the activation
     *  process (which takes at least 3 BIP9 intervals). Only tests that specifically test the
     *  behaviour during activation cannot use this. */
    static constexpr int64_t ALWAYS_ACTIVE = -1;

    /** Special value for nStartTime indicating that the deployment is never active.
     *  This is useful for integrating the code changes for a new feature
     *  prior to deploying it on some or all networks. */
    static constexpr int64_t NEVER_ACTIVE = -2;
};

/**
 * Parameters that influence chain consensus.
 */
struct Params {
    uint256 hashGenesisBlock;
    /**
     * Hashes of blocks that
     * - are known to be consensus valid, and
     * - buried in the chain, and
     * - fail if the default script verify flags are applied.
     */
    std::map<uint256, script_verify_flags> script_flag_exceptions;
    /** Block height and hash at which BIP34 becomes active */
    int BIP34Height;
    uint256 BIP34Hash;
    /** Block height at which BIP65 becomes active */
    int BIP65Height;
    /** Block height at which BIP66 becomes active */
    int BIP66Height;
    /** Block height at which CSV (BIP68, BIP112 and BIP113) becomes active */
    int CSVHeight;
    /** Block height at which Segwit (BIP141, BIP143 and BIP147) becomes active.
     * Note that segwit v0 script rules are enforced on all blocks except the
     * BIP 16 exception blocks. */
    int SegwitHeight;
    /** Don't warn about unknown BIP 9 activations below this height.
     * This prevents us from warning about the CSV, segwit and taproot activations. */
    int MinBIP9WarningHeight;
    std::array<BIP9Deployment,MAX_VERSION_BITS_DEPLOYMENTS> vDeployments;
    /** Proof of work parameters */
    uint256 powLimit;
    bool fPowAllowMinDifficultyBlocks;
    /**
      * Enforce BIP94 timewarp attack mitigation. On testnet4 this also enforces
      * the block storm mitigation.
      */
    bool enforce_BIP94;
    bool fPowNoRetargeting;
    /** Always true, except in unit tests on regtest, where hashRandomX is then zero. */
    bool fPowRandomX{true};
    /** Outputs must be quantum safe (see bitgem/consensus/outputs.h). Always true, except in inherited unit tests on regtest. */
    bool fQuantumSafeOutputs{true};
    /** First height with final blocks by validators (docs/FINALITY.md); the miner then gets 90% of the subsidy. */
    int nFinalityHeight{std::numeric_limits<int>::max()};
    /** Tickets needed before checkpoints can be final (1,000; fewer only in regtest tests). */
    int64_t nFinalityStartTickets{1000};
    /** First height with bonds that can be redeemed at any time (docs/FINALITY.md section 12). */
    int nOpenBondHeight{0};
    /** First height with vault addresses (gem2z..., witness v5): spending one needs an ML-DSA-44 and an SLH-DSA-SHA2-128s
     *  signature. Before it, anyone could take the coins of such an output, so nodes do not relay payments to one. */
    int nVaultHeight{std::numeric_limits<int>::max()};
    /** The growing block size limit (bitgem/consensus/blocksize.h): blocks per period, first and highest limit in bytes. */
    int nBlockSizePeriod{25920};
    uint64_t nBlockSizeStart{2'000'000};
    uint64_t nBlockSizeMax{8'000'000};
    /** The monthly balance list (bitgem/consensus/balances.h): blocks between lists, and blocks kept behind the tip (one year). */
    int nBalanceListInterval{8640};
    int nKeepBlocks{105120};
    /** Chain id of the contracts (Ethereum's CHAINID, EIP-155): 4444 on the main network. */
    uint64_t nChainId{4444};
    int64_t nPowTargetSpacing;
    /**
     * Faster rules to try staking, on the test network only: from this height on blocks come every
     * nFastSpacing seconds and mined coins can be spent after nFastMaturity blocks, and the first
     * nFastBonusBlocks blocks issue nFastBonus. From nFastEndHeight the normal times are back; the
     * rules stay here because the blocks in between need them. Never on the main network.
     */
    int nFastHeight{std::numeric_limits<int>::max()};
    int nFastEndHeight{std::numeric_limits<int>::max()};
    int64_t nFastSpacing{60};
    int nFastMaturity{10};
    int nFastBonusBlocks{10};
    int64_t nFastBonus{10'000 * int64_t{100'000'000}};
    /** Seconds between blocks that the difficulty of the block at this height aims for. */
    int64_t SpacingAt(int height) const { return height >= nFastHeight && height < nFastEndHeight ? nFastSpacing : nPowTargetSpacing; }
    /** Blocks after which a transaction in the block at this height can spend mined coins. */
    int MaturityAt(int height) const
    {
        if (height < nFastHeight) return COINBASE_MATURITY;
        if (height < nFastEndHeight) return nFastMaturity;
        // Back to normal by one block per block, so a coin that can be spent stays so and a waiting
        // transaction never becomes invalid.
        return std::min(COINBASE_MATURITY, nFastMaturity + (height - nFastEndHeight));
    }
    int64_t nPowTargetTimespan;
    std::chrono::seconds PowTargetSpacing() const
    {
        return std::chrono::seconds{nPowTargetSpacing};
    }
    int64_t DifficultyAdjustmentInterval() const { return nPowTargetTimespan / nPowTargetSpacing; }
    /** The best chain should have at least this much work */
    uint256 nMinimumChainWork;
    /** By default assume that the signatures in ancestors of this block are valid */
    uint256 defaultAssumeValid;

    /**
     * If true, witness commitments contain a payload equal to a Bitcoin Script solution
     * to the signet challenge. See BIP325.
     */
    bool signet_blocks{false};
    std::vector<uint8_t> signet_challenge;

    int DeploymentHeight(BuriedDeployment dep) const
    {
        switch (dep) {
        case DEPLOYMENT_HEIGHTINCB:
            return BIP34Height;
        case DEPLOYMENT_CLTV:
            return BIP65Height;
        case DEPLOYMENT_DERSIG:
            return BIP66Height;
        case DEPLOYMENT_CSV:
            return CSVHeight;
        case DEPLOYMENT_SEGWIT:
            return SegwitHeight;
        } // no default case, so the compiler can warn about missing cases
        return std::numeric_limits<int>::max();
    }
};

} // namespace Consensus

#endif // BITCOIN_CONSENSUS_PARAMS_H
