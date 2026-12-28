// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// bitgem-miner: looks for proofs of work with RandomX fast mode, for the app Bitgem Miner.
// It has no network and knows no address. With --light it uses 256 MB and is much slower (only for tests).
// On Linux with several memory nodes (more than one processor) every node gets a copy of the memory of its own.
// Only for measuring: --secure and --rwx choose how generated code is protected, --nodes <n> pretends there are n nodes.
// It reads one command per line and exits at the end of the input:
//   job <id> <first 112 bytes of the header, hex> <target, 64 hex digits>
//   verify <id> <whole header of 144 bytes, hex>   checks the work of somebody else (mining together)
//   threads <count>
//   limit <percent>   how much of its time every thread works, 1 to 100; it sleeps in between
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
#ifdef __linux__
#include <fstream>
#include <sched.h>
#include <sys/mman.h>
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
std::atomic<int> g_threads{1}, g_busy{0}, g_limit{100};
std::atomic<uint64_t> g_hashes{0};
//! A sample of the work of the first thread, only to show it.
std::atomic<uint32_t> g_sample_nonce{0};
std::atomic<uint64_t> g_sample_result{0};
/** A group of processors with memory of their own. Nearly every computer has one; servers with two processors have two or more. */
struct Node {
    std::vector<int> cpus; //!< Empty: any, the threads are not bound.
    randomx_dataset* dataset{nullptr};
};
std::vector<Node> g_nodes; //!< Made once, before the first worker starts.
int g_pretend_nodes{0};
randomx_cache* g_cache{nullptr}; //!< Only with --light, instead of the dataset.
bool g_light{false};
bool g_secure{false}; //!< See MakeVM.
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

/** The processors of a list as Linux writes it: 0-43,88-131 */
std::vector<int> ParseCpus(const std::string& list)
{
    std::vector<int> cpus;
    std::istringstream in{list};
    for (std::string part; std::getline(in, part, ',');) {
        int from{0}, to{0};
        const int n{std::sscanf(part.c_str(), "%d-%d", &from, &to)};
        if (n < 1) continue;
        for (int c{from}; c <= (n == 2 ? to : from); ++c) cpus.push_back(c);
    }
    return cpus;
}

/** The memory nodes of this computer that this program may use. One node without a list when there is nothing to divide. */
std::vector<Node> FindNodes()
{
    std::vector<Node> nodes;
#ifdef __linux__
    if (g_light) return std::vector<Node>(1);
    cpu_set_t allowed;
    CPU_ZERO(&allowed);
    if (sched_getaffinity(0, sizeof(allowed), &allowed) == 0) {
        std::string online;
        std::ifstream{"/sys/devices/system/node/online"} >> online;
        for (const int id : ParseCpus(online)) {
            std::string list;
            std::ifstream{"/sys/devices/system/node/node" + std::to_string(id) + "/cpulist"} >> list;
            Node node;
            for (const int c : ParseCpus(list)) if (c < CPU_SETSIZE && CPU_ISSET(c, &allowed)) node.cpus.push_back(c);
            if (!node.cpus.empty()) nodes.push_back(std::move(node));
        }
    }
    if (g_pretend_nodes > 1 && !nodes.empty()) nodes.resize(g_pretend_nodes, nodes[0]);
    // Every copy takes 2.1 GB. Leave 2 GB for the rest.
    uint64_t free_kb{0};
    std::ifstream info{"/proc/meminfo"};
    for (std::string line; std::getline(info, line);) {
        unsigned long long kb;
        if (std::sscanf(line.c_str(), "MemAvailable: %llu", &kb) == 1) free_kb = kb;
    }
    if (free_kb < (nodes.size() * 2200ULL + 2048) << 10) nodes.clear();
#endif
    if (nodes.size() < 2) return std::vector<Node>(1);
    return nodes;
}

/** Keep the calling thread at the processors of a node. New memory then comes from the node, too. */
void Bind([[maybe_unused]] const Node& node)
{
#ifdef __linux__
    if (node.cpus.empty()) return;
    cpu_set_t set;
    CPU_ZERO(&set);
    for (const int c : node.cpus) CPU_SET(c, &set);
    sched_setaffinity(0, sizeof(set), &set);
#endif
}

/** Whether the system gives memory that is writable and executable at once. Hardened systems refuse it. */
bool MayWriteAndExecute()
{
#ifdef __linux__
    void* p{mmap(nullptr, 4096, PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_PRIVATE, -1, 0)};
    if (p == MAP_FAILED) return false;
    const bool may{mprotect(p, 4096, PROT_READ | PROT_WRITE | PROT_EXEC) == 0};
    munmap(p, 4096);
    return may;
#elif defined(_WIN32)
    void* p{VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)};
    if (!p) return false;
    DWORD before;
    const bool may{VirtualProtect(p, 4096, PAGE_EXECUTE_READWRITE, &before) != 0};
    VirtualFree(p, 0, MEM_RELEASE);
    return may;
#else
    return true;
#endif
}

randomx_vm* MakeVM(randomx_dataset* dataset)
{
    const int flags{randomx_get_flags() | RANDOMX_FLAG_V2 | (g_light ? 0 : RANDOMX_FLAG_FULL_MEM)};
    // SECURE: generated code is never writable and executable at once. That asks the system 16 times for every hash to change
    // the rights of memory, and the threads of a program can do so only one after another: with many threads they mostly wait.
    // The code comes only from the hashes of our own jobs, so the miner goes without, unless the system insists.
    const int secure{g_secure ? RANDOMX_FLAG_SECURE : 0};
    randomx_vm* vm{nullptr};
    if (g_large) vm = randomx_create_vm(static_cast<randomx_flags>(flags | secure | RANDOMX_FLAG_LARGE_PAGES), g_cache, dataset);
    if (!vm) vm = randomx_create_vm(static_cast<randomx_flags>(flags | secure), g_cache, dataset);
    if (!vm) vm = randomx_create_vm(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT), g_cache, dataset);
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
    using Clock = std::chrono::steady_clock;
    auto mark{Clock::now()};
    double owed{0}; // seconds to sleep for the work since the last sleep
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
        if (const int limit{g_limit.load(std::memory_order_relaxed)}; limit < 100) {
            const auto now{Clock::now()};
            owed += std::chrono::duration<double>(now - mark).count() * (100 - limit) / limit;
            mark = now;
            // Short sleeps are never exact, so what was slept too long counts for the next one.
            while (owed > 0.02 && !stopped() && g_limit.load(std::memory_order_relaxed) == limit) {
                std::this_thread::sleep_for(std::chrono::duration<double>(std::min(owed, 0.05)));
                const auto woke{Clock::now()};
                owed -= std::chrono::duration<double>(woke - mark).count();
                mark = woke;
            }
            owed = std::max(owed, -0.05);
        } else {
            mark = Clock::now();
            owed = 0;
        }
    }
}

void Work(int index)
{
    const Node& node{g_nodes[index % g_nodes.size()]};
    Bind(node);
    randomx_vm* vm{nullptr};
    uint64_t finished{~uint64_t{0}};
    while (true) {
        ++g_busy;
        const uint64_t generation{g_generation};
        const auto job{CurrentJob()};
        if (job && index < g_threads && generation != finished) {
            if (!vm && !(vm = MakeVM(node.dataset))) { Say("error There is not enough free memory for %d threads.\n", index + 1); --g_busy; return; }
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
    if (!g_nodes[0].dataset) {
        if (EnoughMemory()) {
            g_large = true;
            for (Node& node : g_nodes) {
                // On a thread of the node, because large pages are taken at once.
                std::thread{[&] {
                    Bind(node);
                    node.dataset = randomx_alloc_dataset(RANDOMX_FLAG_LARGE_PAGES);
                    if (node.dataset) return;
                    g_large = false;
                    node.dataset = randomx_alloc_dataset(RANDOMX_FLAG_DEFAULT);
#ifdef __linux__
                    // Not reserved, but Linux may still put it together from large pages while it is filled.
                    if (node.dataset) madvise(randomx_get_dataset_memory(node.dataset), randomx_dataset_item_count() * RANDOMX_DATASET_ITEM_SIZE, MADV_HUGEPAGE);
#endif
                }}.join();
            }
        }
        if (std::ranges::any_of(g_nodes, [](const Node& n) { return !n.dataset; })) { Say("error Mining needs 2.5 GB of free memory. Close some other programs and try again.\n"); return false; }
    }
    const int flags{randomx_get_flags() & (RANDOMX_FLAG_JIT | RANDOMX_FLAG_ARGON2)};
    randomx_cache* cache{randomx_alloc_cache(static_cast<randomx_flags>(flags))};
    if (!cache) cache = randomx_alloc_cache(static_cast<randomx_flags>(flags & ~RANDOMX_FLAG_JIT));
    if (!cache) { Say("error Mining needs 2.5 GB of free memory. Close some other programs and try again.\n"); return false; }
    randomx_init_cache(cache, key.data(), key.size());
    const unsigned long items{randomx_dataset_item_count()}, part{items / 200};
    // Every node fills its own copy, so that the memory is taken from there.
    std::vector<std::atomic<unsigned long>> next(g_nodes.size());
    std::vector<std::thread> workers;
    const int count{std::max(static_cast<int>(g_nodes.size()), static_cast<int>(g_threads))};
    for (int i{0}; i < count; ++i) workers.emplace_back([&, n = i % g_nodes.size()] {
        Bind(g_nodes[n]);
        for (unsigned long at; (at = next[n].fetch_add(part)) < items;) {
            randomx_init_dataset(g_nodes[n].dataset, cache, at, std::min(part, items - at));
            if (n == 0) Say("prepare %d\n", static_cast<int>(std::min<unsigned long>(99, at / (items / 100))));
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
    for (int i{1}; i < argc; ++i) {
        const std::string a{argv[i]};
        if (a == "--light") g_light = true;
        else if (a == "--secure") g_secure = true;
        else if (a == "--rwx") g_secure = false;
        else if (a == "--nodes" && i + 1 < argc) g_pretend_nodes = std::clamp(std::atoi(argv[++i]), 0, 64);
    }
    if (!MayWriteAndExecute()) g_secure = true;
    g_nodes = FindNodes();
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
        } else if (command == "limit") {
            int n{0};
            if (in >> n) g_limit = std::clamp(n, 1, 100);
        } else if (command == "pause") {
            { std::lock_guard lock{g_mutex}; g_wanted.reset(); }
            SetJob(nullptr);
        }
    }
    std::_Exit(0);
}
