// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/mining/pow_randomx.h>

#include <hash.h>
#include <pow.h>
#include <primitives/block.h>
#include <randomx/src/randomx.h>
#include <serialize.h>
#include <span.h>
#include <streams.h>
#include <sync.h>
#include <util/check.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <limits>
#include <memory>
#include <new>
#include <set>
#include <string>
#include <thread>
#include <vector>

namespace {

using HeaderBytes = std::array<unsigned char, CBlockHeader::SIZE>;

HeaderBytes Serialize(const CBlockHeader& header)
{
    HeaderBytes out;
    SpanWriter{MakeWritableByteSpan(out)} << header;
    return out;
}

randomx_flags WithFlags(randomx_flags flags, int extra) { return static_cast<randomx_flags>(flags | extra); }

struct CacheDeleter { void operator()(randomx_cache* p) const { randomx_release_cache(p); } };
struct VMDeleter { void operator()(randomx_vm* p) const { randomx_destroy_vm(p); } };
using CachePtr = std::shared_ptr<randomx_cache>;
using VMPtr = std::unique_ptr<randomx_vm, VMDeleter>;

/** Shares the 256 MiB RandomX caches and the virtual machines between threads. */
class LightRandomX
{
    struct Entry {
        uint256 key;
        CachePtr cache;
    };

    Mutex m_mutex;
    //! Most recently used first. Two, for the moment one key succeeds another.
    std::vector<Entry> m_caches GUARDED_BY(m_mutex);
    std::vector<VMPtr> m_idle GUARDED_BY(m_mutex);
    static constexpr size_t MAX_CACHES{2};
    static constexpr size_t MAX_IDLE_VMS{16};

public:
    static CachePtr MakeCache(const uint256& key)
    {
        // Unlike a virtual machine, a cache only accepts these flags.
        const int flags{randomx_get_flags() & (RANDOMX_FLAG_JIT | RANDOMX_FLAG_ARGON2)};
        randomx_cache* cache{randomx_alloc_cache(static_cast<randomx_flags>(flags))};
        if (!cache) cache = randomx_alloc_cache(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT));
        if (!cache) throw std::bad_alloc{};
        CachePtr ret{cache, CacheDeleter{}};
        randomx_init_cache(cache, key.data(), key.size());
        return ret;
    }

    static VMPtr MakeVM(randomx_cache* cache)
    {
        const randomx_flags flags{WithFlags(randomx_get_flags(), RANDOMX_FLAG_V2)};
        // SECURE: generated code is never writable and executable at once.
        randomx_vm* vm{randomx_create_vm(WithFlags(flags, RANDOMX_FLAG_SECURE), cache, nullptr)};
        if (!vm) vm = randomx_create_vm(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT), cache, nullptr);
        if (!vm) throw std::bad_alloc{};
        return VMPtr{vm};
    }

    uint256 Hash(const uint256& key, std::span<const unsigned char> input) EXCLUSIVE_LOCKS_REQUIRED(!m_mutex)
    {
        CachePtr cache;
        VMPtr vm;
        {
            LOCK(m_mutex);
            auto it{std::ranges::find(m_caches, key, &Entry::key)};
            if (it == m_caches.end()) {
                // Drop the oldest first, to not hold a third one in memory.
                // Idle machines may still point at it, so they go too.
                if (m_caches.size() >= MAX_CACHES) {
                    m_idle.clear();
                    m_caches.pop_back();
                }
                m_caches.insert(m_caches.begin(), Entry{key, MakeCache(key)});
            } else {
                std::rotate(m_caches.begin(), it, it + 1);
            }
            cache = m_caches.front().cache;
            if (!m_idle.empty()) {
                vm = std::move(m_idle.back());
                m_idle.pop_back();
            }
        }
        if (vm) {
            randomx_vm_set_cache(vm.get(), cache.get());
        } else {
            vm = MakeVM(cache.get());
        }
        uint256 out;
        randomx_calculate_hash(vm.get(), input.data(), input.size(), out.data());
        LOCK(m_mutex);
        const bool in_use{std::ranges::find(m_caches, cache, &Entry::cache) != m_caches.end()};
        if (in_use && m_idle.size() < MAX_IDLE_VMS) m_idle.push_back(std::move(vm));
        return out;
    }
};

LightRandomX& Light()
{
    static LightRandomX instance;
    return instance;
}

/** Remembers the ids of headers whose full proof of work was checked. */
class VerifiedHeaders
{
    Mutex m_mutex;
    std::set<uint256> m_current GUARDED_BY(m_mutex);
    std::set<uint256> m_previous GUARDED_BY(m_mutex);
    static constexpr size_t MAX_SIZE{10'000};

public:
    bool Contains(const uint256& id) EXCLUSIVE_LOCKS_REQUIRED(!m_mutex)
    {
        LOCK(m_mutex);
        return m_current.contains(id) || m_previous.contains(id);
    }

    void Add(const uint256& id) EXCLUSIVE_LOCKS_REQUIRED(!m_mutex)
    {
        LOCK(m_mutex);
        if (m_current.size() >= MAX_SIZE) {
            m_previous = std::move(m_current);
            m_current.clear();
        }
        m_current.insert(id);
    }
};

VerifiedHeaders& Verified()
{
    static VerifiedHeaders instance;
    return instance;
}

} // namespace

uint256 GetRandomXKey(uint32_t block_time)
{
    return (HashWriter{} << std::string{"Bitgem RandomX key"} << uint64_t{block_time} / uint64_t{RANDOMX_KEY_SPAN}).GetHash();
}

uint256 ComputeRandomXHash(const CBlockHeader& header)
{
    const HeaderBytes bytes{Serialize(header)};
    return Light().Hash(GetRandomXKey(header.nTime), std::span{bytes}.first<CBlockHeader::POW_INPUT_SIZE>());
}

uint256 GetPowCommitment(const CBlockHeader& header)
{
    const HeaderBytes bytes{Serialize(header)};
    uint256 out;
    randomx_calculate_commitment(bytes.data(), CBlockHeader::POW_INPUT_SIZE, header.hashRandomX.data(), out.data());
    return out;
}

bool CheckHeaderCommitment(const CBlockHeader& header, const Consensus::Params& params)
{
    return CheckProofOfWork(GetPowCommitment(header), header.nBits, params);
}

bool CheckHeaderProofOfWork(const CBlockHeader& header, const Consensus::Params& params)
{
    if (!CheckHeaderCommitment(header, params)) return false;
    if (EnableFuzzDeterminism()) return true;
    if (!params.fPowRandomX) return header.hashRandomX.IsNull();

    const uint256 id{header.GetHash()};
    if (Verified().Contains(id)) return true;
    if (ComputeRandomXHash(header) != header.hashRandomX) return false;
    Verified().Add(id);
    return true;
}

void PrecheckHeadersProofOfWork(std::span<const CBlockHeader* const> headers, const Consensus::Params& params)
{
    if (headers.empty() || !params.fPowRandomX || EnableFuzzDeterminism()) return;

    std::atomic<size_t> next{0};
    std::atomic<bool> stop{false};
    const auto work{[&] {
        // Every header before an invalid one was already taken by some thread,
        // so it is still checked.
        while (!stop) {
            const size_t i{next++};
            if (i >= headers.size()) return;
            try {
                if (!CheckHeaderProofOfWork(*headers[i], params)) stop = true;
            } catch (const std::bad_alloc&) {
                stop = true; // The caller checks again and reports it.
            }
        }
    }};

    const size_t count{std::min<size_t>({headers.size(), std::max(1U, std::thread::hardware_concurrency()), 16})};
    std::vector<std::thread> threads;
    threads.reserve(count);
    for (size_t i{1}; i < count; ++i) threads.emplace_back(work);
    work();
    for (auto& thread : threads) thread.join();
}

bool FindProofOfWork(CBlockHeader& header, const Consensus::Params& params, uint64_t& max_tries, const std::function<bool()>& interrupted, uint32_t step)
{
    header.hashRandomX.SetNull();
    while (max_tries > 0 && !interrupted()) {
        --max_tries;
        if (params.fPowRandomX) header.hashRandomX = ComputeRandomXHash(header);
        if (CheckHeaderCommitment(header, params)) return true;
        if (header.nNonce > std::numeric_limits<uint32_t>::max() - step) return false;
        header.nNonce += step;
    }
    return false;
}

bool FindProofOfWorkFast(CBlockHeader& header, const Consensus::Params& params, int threads, const std::function<bool()>& interrupted, std::atomic<uint64_t>* hashes)
{
    threads = std::max(threads, 1);
    std::atomic<uint64_t> unused{0};
    std::atomic<uint64_t>& count{hashes ? *hashes : unused};
    const auto light{[&] {
        uint64_t tries{std::numeric_limits<uint64_t>::max()};
        const bool ok{FindProofOfWork(header, params, tries, interrupted)};
        count += std::numeric_limits<uint64_t>::max() - tries;
        return ok;
    }};
    if (!params.fPowRandomX) return light();

    struct DatasetDeleter { void operator()(randomx_dataset* p) const { randomx_release_dataset(p); } };
    const randomx_flags base{randomx_get_flags()};
    std::unique_ptr<randomx_dataset, DatasetDeleter> dataset{randomx_alloc_dataset(WithFlags(RANDOMX_FLAG_DEFAULT, base & RANDOMX_FLAG_LARGE_PAGES))};
    if (!dataset) dataset.reset(randomx_alloc_dataset(RANDOMX_FLAG_DEFAULT));
    if (!dataset) return light();

    // Fill the dataset from the light-mode cache, on all threads.
    {
        const CachePtr cache{LightRandomX::MakeCache(GetRandomXKey(header.nTime))};
        const unsigned long items{randomx_dataset_item_count()};
        std::vector<std::thread> workers;
        for (int i{0}; i < threads; ++i) {
            const unsigned long first{items * i / threads}, last{items * (i + 1) / threads};
            workers.emplace_back([&, first, last] { randomx_init_dataset(dataset.get(), cache.get(), first, last - first); });
        }
        for (auto& w : workers) w.join();
    }

    const randomx_flags flags{WithFlags(base, RANDOMX_FLAG_V2 | RANDOMX_FLAG_FULL_MEM)};
    std::atomic<bool> found{false};
    CBlockHeader result;
    const auto search{[&](uint32_t offset) {
        randomx_vm* raw{randomx_create_vm(WithFlags(flags, RANDOMX_FLAG_SECURE), nullptr, dataset.get())};
        if (!raw) raw = randomx_create_vm(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT), nullptr, dataset.get());
        if (!raw) return;
        const VMPtr vm{raw};
        CBlockHeader h{header};
        h.hashRandomX.SetNull();
        uint64_t local{0};
        for (uint64_t nonce{uint64_t{header.nNonce} + offset}; nonce <= std::numeric_limits<uint32_t>::max(); nonce += threads) {
            if ((local & 0xff) == 0) {
                count += 0x100 * (local != 0);
                if (found.load(std::memory_order_relaxed) || interrupted()) break;
            }
            h.nNonce = static_cast<uint32_t>(nonce);
            const HeaderBytes bytes{Serialize(h)};
            randomx_calculate_hash(vm.get(), bytes.data(), CBlockHeader::POW_INPUT_SIZE, h.hashRandomX.data());
            ++local;
            if (CheckHeaderCommitment(h, params) && !found.exchange(true)) {
                result = h;
                break;
            }
            h.hashRandomX.SetNull();
        }
        count += local & 0xff;
    }};
    std::vector<std::thread> workers;
    for (int i{0}; i < threads; ++i) workers.emplace_back(search, static_cast<uint32_t>(i));
    for (auto& w : workers) w.join();
    if (!found) return false;
    // The light mode used by every node must agree with what was found.
    if (!CheckHeaderProofOfWork(result, params)) return false;
    header = result;
    return true;
}
