// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// bitgem-miner: looks for proofs of work with RandomX fast mode, for the app Bitgem Miner.
// It has no network and knows no address. With --light it uses 256 MB and is much slower (only for tests).
// It reads one command per line and exits at the end of the input:
//   job <id> <first 112 bytes of the header, hex> <target, 64 hex digits>
//   verify <id> <whole header of 144 bytes, hex>   checks the work of somebody else (mining together)
//   threads <count>
//   pause
// It writes one answer per line:
//   prepare <percent>            fills the memory, at the start and when the weekly key changes
//   pages <1 when the memory is in large pages, which is faster, else 0>
//   ready
//   hashes <count since start> <a nonce just tried> <the top 64 bits of its result, hex>   twice a second
//   found <id> <nonce> <hashRandomX, hex in the order of the header> <commitment, 64 hex digits>
//   verified <id> <1 when hashRandomX is right, else 0> <commitment, 64 hex digits>
//   error <text>

#include <arith_uint256.h>
#include <primitives/block.h>
#include <streams.h>
#include <bitgem/mining/pow_randomx.h>
#include <crypto/common.h>
#include <randomx/src/randomx.h>
#include <uint256.h>
#include <util/strencodings.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <deque>
#include <cstdio>
#include <cstdlib>
#include <iostream>
#include <memory>
#include <mutex>
#include <optional>
#include <random>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#endif

using namespace std::chrono_literals;

namespace {

constexpr size_t INPUT_SIZE{112};
constexpr size_t TIME_AT{68}, NONCE_AT{76};
constexpr int MAX_THREADS{1024};

struct Job {
    std::string id;
    std::array<unsigned char, INPUT_SIZE> input;
    arith_uint256 target;
    uint32_t start; //!< A random first nonce, so that blocks of one miner show no pattern.
};

std::mutex g_out_mutex;
template <typename... Args>
void Say(const char* format, Args... args)
{
    std::lock_guard lock{g_out_mutex};
    std::printf(format, args...);
    std::fflush(stdout);
}

std::mutex g_mutex;
std::optional<Job> g_wanted;       //!< What the app asked for last.
std::shared_ptr<const Job> g_job;  //!< What the workers do. Empty: nothing.
std::atomic<uint64_t> g_generation{0};
std::atomic<int> g_threads{1}, g_busy{0};
std::atomic<uint64_t> g_hashes{0};
//! A sample of the work of the first thread, only to show it.
std::atomic<uint32_t> g_sample_nonce{0};
std::atomic<uint64_t> g_sample_result{0};
randomx_dataset* g_dataset{nullptr};
randomx_cache* g_cache{nullptr}; //!< Only with --light, instead of the dataset.
bool g_light{false};
bool g_large{false}; //!< The dataset is in large pages (2 MB). Needs the right to lock pages in memory, or huge pages on Linux.

std::shared_ptr<const Job> CurrentJob()
{
    std::lock_guard lock{g_mutex};
    return g_job;
}

void SetJob(std::shared_ptr<const Job> job)
{
    std::lock_guard lock{g_mutex};
    g_job = std::move(job);
    ++g_generation;
}

randomx_vm* MakeVM()
{
    const int flags{randomx_get_flags() | RANDOMX_FLAG_V2 | (g_light ? 0 : RANDOMX_FLAG_FULL_MEM)};
    // SECURE: generated code is never writable and executable at once.
    randomx_vm* vm{nullptr};
    if (g_large) vm = randomx_create_vm(static_cast<randomx_flags>(flags | RANDOMX_FLAG_SECURE | RANDOMX_FLAG_LARGE_PAGES), g_cache, g_dataset);
    if (!vm) vm = randomx_create_vm(static_cast<randomx_flags>(flags | RANDOMX_FLAG_SECURE), g_cache, g_dataset);
    if (!vm) vm = randomx_create_vm(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT), g_cache, g_dataset);
    return vm;
}

void Search(randomx_vm* vm, const Job& job, uint64_t generation, int index)
{
    const auto stopped{[&] { return g_generation.load(std::memory_order_relaxed) != generation || index >= g_threads.load(std::memory_order_relaxed); }};
    auto input{job.input};
    // Every thread has a part of the nonces of its own, whatever the number of threads is later.
    uint32_t nonce{job.start + static_cast<uint32_t>(index) * (0xffffffffU / MAX_THREADS)};
    WriteLE32(input.data() + NONCE_AT, nonce);
    randomx_calculate_hash_first(vm, input.data(), INPUT_SIZE);
    uint256 hash, commitment;
    while (true) {
        const auto done{input};
        const uint32_t done_nonce{nonce};
        WriteLE32(input.data() + NONCE_AT, ++nonce);
        const bool last{stopped()};
        // Gives the hash of the input before, while it starts with the next one.
        if (last) randomx_calculate_hash_last(vm, hash.data());
        else randomx_calculate_hash_next(vm, input.data(), INPUT_SIZE, hash.data());
        g_hashes.fetch_add(1, std::memory_order_relaxed);
        randomx_calculate_commitment(done.data(), INPUT_SIZE, hash.data(), commitment.data());
        if (index == 0) {
            g_sample_nonce.store(done_nonce, std::memory_order_relaxed);
            g_sample_result.store((UintToArith256(commitment) >> 192).GetLow64(), std::memory_order_relaxed);
        }
        if (UintToArith256(commitment) <= job.target) {
            uint64_t expected{generation};
            // Only the first find of a job counts. The others stop until there is a new job.
            if (g_generation.compare_exchange_strong(expected, generation + 1)) {
                Say("found %s %u %s %s\n", job.id.c_str(), done_nonce, HexStr(hash).c_str(), commitment.GetHex().c_str());
                { std::lock_guard lock{g_mutex}; if (g_job.get() == &job) g_job.reset(); }
            }
        }
        if (last) return;
    }
}

void Work(int index)
{
    randomx_vm* vm{nullptr};
    uint64_t finished{~uint64_t{0}};
    while (true) {
        ++g_busy;
        const uint64_t generation{g_generation};
        const auto job{CurrentJob()};
        if (job && index < g_threads && generation != finished) {
            if (!vm && !(vm = MakeVM())) { Say("error There is not enough free memory for %d threads.\n", index + 1); --g_busy; return; }
            Search(vm, *job, generation, index);
            if (g_generation != generation) finished = generation;
        }
        --g_busy;
        std::this_thread::sleep_for(5ms);
    }
}

bool EnoughMemory()
{
#ifdef _WIN32
    MEMORYSTATUSEX m{};
    m.dwLength = sizeof(m);
    if (GlobalMemoryStatusEx(&m)) return m.ullAvailPhys > 2500ULL << 20;
#endif
    return true;
}

/** Fill the 2 GiB of memory for a key, on many threads. */
bool Prepare(const uint256& key)
{
    Say("prepare 0\n");
    if (g_light) {
        // The workers keep this cache, it is filled again in place.
        const int flags{randomx_get_flags() & (RANDOMX_FLAG_JIT | RANDOMX_FLAG_ARGON2)};
        if (!g_cache) g_cache = randomx_alloc_cache(static_cast<randomx_flags>(flags));
        if (!g_cache) g_cache = randomx_alloc_cache(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT));
        if (!g_cache) { Say("error Mining needs 256 MB of free memory.\n"); return false; }
        randomx_init_cache(g_cache, key.data(), key.size());
        Say("ready\n");
        return true;
    }
    if (!g_dataset) {
        if (EnoughMemory()) {
            g_dataset = randomx_alloc_dataset(RANDOMX_FLAG_LARGE_PAGES);
            g_large = g_dataset != nullptr;
            if (!g_dataset) g_dataset = randomx_alloc_dataset(RANDOMX_FLAG_DEFAULT);
        }
        if (!g_dataset) { Say("error Mining needs 2.5 GB of free memory. Close some other programs and try again.\n"); return false; }
    }
    const int flags{randomx_get_flags() & (RANDOMX_FLAG_JIT | RANDOMX_FLAG_ARGON2)};
    randomx_cache* cache{randomx_alloc_cache(static_cast<randomx_flags>(flags))};
    if (!cache) cache = randomx_alloc_cache(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT));
    if (!cache) { Say("error Mining needs 2.5 GB of free memory. Close some other programs and try again.\n"); return false; }
    randomx_init_cache(cache, key.data(), key.size());
    const unsigned long items{randomx_dataset_item_count()}, part{items / 200};
    std::atomic<unsigned long> next{0};
    std::vector<std::thread> workers;
    const int count{std::max(1, static_cast<int>(g_threads))};
    for (int i{0}; i < count; ++i) workers.emplace_back([&] {
        for (unsigned long at; (at = next.fetch_add(part)) < items;) {
            randomx_init_dataset(g_dataset, cache, at, std::min(part, items - at));
            Say("prepare %d\n", static_cast<int>(std::min<unsigned long>(99, at / (items / 100))));
        }
    });
    for (auto& w : workers) w.join();
    randomx_release_cache(cache);
    Say("pages %d\n", g_large ? 1 : 0);
    Say("ready\n");
    return true;
}

/** Hand the wanted job to the workers, after the memory was filled for its key. */
void Control()
{
    std::optional<uint256> key;
    std::vector<std::thread> workers;
    std::random_device random;
    auto told{std::chrono::steady_clock::now()};
    while (true) {
        std::optional<Job> job;
        { std::lock_guard lock{g_mutex}; job.swap(g_wanted); }
        if (job) {
            job->start = random();
            const uint256 wanted{GetRandomXKey(ReadLE32(job->input.data() + TIME_AT))};
            if (key != wanted) {
                SetJob(nullptr);
                // A worker that is busy could still read the memory.
                while (g_busy > 0) std::this_thread::sleep_for(1ms);
                key.reset();
                if (!Prepare(wanted)) std::_Exit(2);
                key = wanted;
                std::lock_guard lock{g_mutex};
                if (g_wanted) continue; // a newer one came in the meantime
            }
            SetJob(std::make_shared<const Job>(*job));
        }
        while (key && static_cast<int>(workers.size()) < g_threads) workers.emplace_back(Work, static_cast<int>(workers.size()));
        if (const auto now{std::chrono::steady_clock::now()}; key && now - told > 500ms) {
            told = now;
            Say("hashes %llu %u %016llx\n", static_cast<unsigned long long>(g_hashes), g_sample_nonce.load(), static_cast<unsigned long long>(g_sample_result.load()));
        }
        std::this_thread::sleep_for(20ms);
    }
}

/** Checks of the work of others, on threads of their own, so that mining goes on. */
std::mutex g_verify_mutex;
std::condition_variable g_verify_wake;
std::deque<std::pair<std::string, std::vector<unsigned char>>> g_verify;

void Verify()
{
    while (true) {
        std::pair<std::string, std::vector<unsigned char>> item;
        {
            std::unique_lock lock{g_verify_mutex};
            g_verify_wake.wait(lock, [] { return !g_verify.empty(); });
            item = std::move(g_verify.front());
            g_verify.pop_front();
        }
        CBlockHeader header;
        try { SpanReader{item.second} >> header; } catch (const std::exception&) { Say("verified %s 0 %s\n", item.first.c_str(), uint256::ZERO.GetHex().c_str()); continue; }
        // Light mode: 256 MB for each weekly key, also for keys that are not the one being mined.
        const bool right{ComputeRandomXHash(header) == header.hashRandomX};
        Say("verified %s %d %s\n", item.first.c_str(), right ? 1 : 0, GetPowCommitment(header).GetHex().c_str());
    }
}

} // namespace

int main(int argc, char** argv)
{
    g_light = argc > 1 && std::string{argv[1]} == "--light";
#ifdef _WIN32
    // Give way to other programs, but do not let Windows treat this as something that may run slowly.
    SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);
    PROCESS_POWER_THROTTLING_STATE power{PROCESS_POWER_THROTTLING_CURRENT_VERSION, PROCESS_POWER_THROTTLING_EXECUTION_SPEED, 0};
    SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &power, sizeof(power));
#endif
    std::thread{Control}.detach();
    for (int i{0}; i < 2; ++i) std::thread{Verify}.detach();
    std::string line;
    while (std::getline(std::cin, line)) {
        std::istringstream in{line};
        std::string command;
        in >> command;
        if (command == "job") {
            Job job;
            std::string header, target;
            in >> job.id >> header >> target;
            const auto bytes{TryParseHex<unsigned char>(header)};
            const auto limit{uint256::FromHex(target)};
            if (!bytes || bytes->size() != INPUT_SIZE || !limit) { Say("error The job could not be read.\n"); continue; }
            std::ranges::copy(*bytes, job.input.begin());
            job.target = UintToArith256(*limit);
            std::lock_guard lock{g_mutex};
            g_wanted = std::move(job);
        } else if (command == "verify") {
            std::string id, header;
            in >> id >> header;
            auto bytes{TryParseHex<unsigned char>(header)};
            if (!bytes || bytes->size() != INPUT_SIZE + 32) { Say("verified %s 0 %s\n", id.c_str(), uint256::ZERO.GetHex().c_str()); continue; }
            { std::lock_guard lock{g_verify_mutex}; g_verify.emplace_back(id, std::move(*bytes)); }
            g_verify_wake.notify_one();
        } else if (command == "threads") {
            int n{0};
            if (in >> n) g_threads = std::clamp(n, 1, MAX_THREADS);
        } else if (command == "pause") {
            { std::lock_guard lock{g_mutex}; g_wanted.reset(); }
            SetJob(nullptr);
        }
    }
    std::_Exit(0);
}
