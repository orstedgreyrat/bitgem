// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/consensus/blocksize.h>

#include <chain.h>
#include <consensus/params.h>
#include <sync.h>
#include <uint256.h>

#include <algorithm>
#include <map>
#include <tuple>

namespace gemsize {
namespace {
// The limit of a period, by the hash of the last block before it and the rules that made it.
// A period is counted once; after that every block of the next 90 days finds its limit here.
Mutex g_mutex;
std::map<std::tuple<uint256, int, uint64_t, uint64_t>, uint64_t> g_limits GUARDED_BY(g_mutex);
} // namespace

uint64_t Next(uint64_t limit, int64_t full, const Consensus::Params& params)
{
    if (full * 2 <= params.nBlockSizePeriod) return limit; // not more than half: it stays
    return std::min(params.nBlockSizeMax, limit + limit / 10);
}

uint64_t Limit(const CBlockIndex* pindex_prev, const Consensus::Params& params)
{
    const int period = params.nBlockSizePeriod;
    const int height = pindex_prev ? pindex_prev->nHeight + 1 : 0;
    if (period <= 0 || height < period) return params.nBlockSizeStart;
    // The last block of each finished period, newest first, until one whose limit is known.
    const CBlockIndex* end = pindex_prev->GetAncestor(height / period * period - 1);
    std::vector<const CBlockIndex*> todo;
    uint64_t limit = params.nBlockSizeStart;
    {
        LOCK(g_mutex);
        for (const CBlockIndex* p = end; p; p = p->nHeight >= period ? p->GetAncestor(p->nHeight - period) : nullptr) {
            auto it = g_limits.find({p->GetBlockHash(), period, params.nBlockSizeStart, params.nBlockSizeMax});
            if (it != g_limits.end()) { limit = it->second; break; }
            todo.push_back(p);
        }
    }
    // Oldest first: count the full blocks of each period and grow the limit.
    for (auto it = todo.rbegin(); it != todo.rend(); ++it) {
        int64_t full = 0;
        const CBlockIndex* p = *it;
        for (int n = 0; n < period && p; ++n, p = p->pprev) {
            if (uint64_t{p->nSize} * 5 > limit * 4) ++full; // larger than 80% of the limit
        }
        limit = Next(limit, full, params);
        LOCK(g_mutex);
        g_limits[{(*it)->GetBlockHash(), period, params.nBlockSizeStart, params.nBlockSizeMax}] = limit;
    }
    return limit;
}

} // namespace gemsize
