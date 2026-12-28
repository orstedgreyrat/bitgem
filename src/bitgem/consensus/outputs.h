// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CONSENSUS_OUTPUTS_H
#define BITGEM_CONSENSUS_OUTPUTS_H

#include <primitives/transaction.h>
#include <script/script.h>

#include <algorithm>
#include <vector>

/**
 * Bitgem accepts only outputs that a quantum computer cannot steal:
 *  - witness version 2 and higher. Version 2 with 32 bytes is an ML-DSA-44 key
 *    hash. Higher versions are kept for future signature schemes, which a soft
 *    fork can give a meaning, as in BIP 141;
 *  - OP_RETURN outputs, which carry data and can never be spent.
 * Older output types (keys and key hashes for ECDSA and Schnorr, and scripts
 * that may contain them) are not allowed from the first block.
 */
inline bool IsQuantumSafeOutput(const CScript& script)
{
    if (!script.empty() && script[0] == OP_RETURN) return true;
    int version;
    std::vector<unsigned char> program;
    return script.IsWitnessProgram(version, program) && version >= 2;
}

inline bool HasOnlyQuantumSafeOutputs(const CTransaction& tx)
{
    return std::ranges::all_of(tx.vout, [](const CTxOut& out) { return IsQuantumSafeOutput(out.scriptPubKey); });
}

/** Whether a transaction pays to a vault (gem2z...), witness v5 with 32 bytes, or locks GEM for one, v6: see docs/VAULT.md. */
inline bool HasVaultOutput(const CTransaction& tx)
{
    return std::ranges::any_of(tx.vout, [](const CTxOut& out) { return out.scriptPubKey.size() == 34 && (out.scriptPubKey[0] == OP_5 || out.scriptPubKey[0] == OP_6) && out.scriptPubKey[1] == 32; });
}

#endif // BITGEM_CONSENSUS_OUTPUTS_H
