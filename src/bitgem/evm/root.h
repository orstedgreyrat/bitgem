// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_EVM_ROOT_H
#define BITGEM_EVM_ROOT_H

#include <consensus/amount.h>
#include <hash.h>
#include <uint256.h>

#include <array>
#include <cstdint>
#include <utility>
#include <vector>

/**
 * The root of the account state, carried in every block header (docs/CONTRACTS.md 3.3).
 *
 *   slot leaf    = SHA256d("GEMs" || key || value)
 *   storage root = Merkle root of the slot leaves of one account, ordered by key
 *   account leaf = SHA256d("GEMa" || address || balance || nonce || code hash || storage root)
 *   closed leaf  = SHA256d("GEMc" || address), for a contract that deleted itself
 *   state root   = SHA256d("GEMr" || locked deposits || Merkle root of the account leaves, ordered by address)
 *
 * Numbers are 8 bytes, little endian. The Merkle root pairs neighbours with SHA256d(left || right);
 * a last node without a neighbour moves up unchanged, so no node is ever paired with itself.
 * No leaves give 32 zero bytes. A light client proves an account or a slot with the branch
 * from its leaf to the root.
 */
namespace gemevm {

inline uint256 MerkleRoot(std::vector<uint256> nodes)
{
    if (nodes.empty()) return uint256{};
    while (nodes.size() > 1) {
        std::vector<uint256> up;
        up.reserve((nodes.size() + 1) / 2);
        for (size_t i = 0; i + 1 < nodes.size(); i += 2) up.push_back(Hash(nodes[i], nodes[i + 1]));
        if (nodes.size() % 2) up.push_back(nodes.back());
        nodes = std::move(up);
    }
    return nodes[0];
}

inline uint256 StateRoot(CAmount deposits, const uint256& accounts_root)
{
    HashWriter h;
    h << std::array<unsigned char, 4>{'G', 'E', 'M', 'r'} << deposits << accounts_root;
    return h.GetHash();
}

/** The root of a state with no accounts: the root in the header of the genesis block. */
inline uint256 EmptyStateRoot() { return StateRoot(0, uint256{}); }

} // namespace gemevm

#endif // BITGEM_EVM_ROOT_H
