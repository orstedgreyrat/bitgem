// Copyright (c) 2015-present The Bitcoin Core developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or http://www.opensource.org/licenses/mit-license.php.

#include <chain.h>
#include <chainparams.h>
#include <validation.h>
#include <consensus/amount.h>
#include <pow.h>
#include <bitgem/mining/pow_randomx.h>
#include <test/util/random.h>
#include <test/util/common.h>
#include <test/util/setup_common.h>
#include <util/chaintype.h>

#include <boost/test/unit_test.hpp>

#include <cmath>
#include <deque>
#include <vector>

BOOST_FIXTURE_TEST_SUITE(pow_tests, BasicTestingSetup)

namespace {
/** A chain of block indexes whose difficulty follows the consensus rule. */
struct TestChain {
    const Consensus::Params params;
    std::deque<CBlockIndex> blocks;

    explicit TestChain(const Consensus::Params& p) : params{p}
    {
        Add(/*time=*/1'700'000'000, UintToArith256(params.powLimit).GetCompact());
    }

    void Add(int64_t time, uint32_t bits)
    {
        CBlockIndex* prev{blocks.empty() ? nullptr : &blocks.back()};
        CBlockIndex& index{blocks.emplace_back()};
        index.pprev = prev;
        index.nHeight = prev ? prev->nHeight + 1 : 0;
        index.nTime = time;
        index.nBits = bits;
    }

    uint32_t Next() const { return GetNextWorkRequired(&blocks.back(), nullptr, params); }

    static double Hashes(uint32_t bits)
    {
        return (~arith_uint256{} / arith_uint256{}.SetCompact(bits)).getdouble();
    }

    /** Add blocks that take exactly the average time at this hash rate. */
    double Mine(int count, double hashrate)
    {
        double seconds{0};
        for (int i{0}; i < count; ++i) {
            const uint32_t bits{Next()};
            BOOST_REQUIRE(PermittedDifficultyTransition(params, blocks.back().nHeight + 1, blocks.back().nBits, bits));
            seconds = Hashes(bits) / hashrate;
            Add(blocks.back().GetBlockTime() + std::max<int64_t>(1, std::llround(seconds)), bits);
        }
        return seconds;
    }
};
} // namespace

BOOST_AUTO_TEST_CASE(difficulty_follows_hashrate)
{
    TestChain chain{CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus()};
    const uint32_t limit{UintToArith256(chain.params.powLimit).GetCompact()};
    BOOST_CHECK_EQUAL(chain.Next(), limit); // block 1

    // From the easiest difficulty to a network of 64 MH/s, about 15 hashes per second for each hash of the easiest block. The first window
    // (60 blocks) is fast, after about 300 blocks the time is right.
    BOOST_CHECK_LT(chain.Mine(60, 64e6), 60.0);
    BOOST_TEST_MESSAGE("the first 60 blocks took " << (chain.blocks.back().GetBlockTime() - chain.blocks.front().GetBlockTime()) / 60.0 << " minutes");
    BOOST_CHECK_CLOSE(chain.Mine(240, 64e6), 300.0, 1.0);
    BOOST_TEST_MESSAGE("300 blocks from the start took " << (chain.blocks.back().GetBlockTime() - chain.blocks.front().GetBlockTime()) / 3600.0 << " hours");

    // Ten times the miners join, then leave again.
    BOOST_CHECK_CLOSE(chain.Mine(200, 64e7), 300.0, 1.0);
    const int64_t left{chain.blocks.back().GetBlockTime()};
    BOOST_CHECK_LT(chain.Mine(10, 64e6), 1800.0);
    BOOST_CHECK_CLOSE(chain.Mine(190, 64e6), 300.0, 1.0);
    BOOST_TEST_MESSAGE("200 blocks after 90% of the miners left took " << (chain.blocks.back().GetBlockTime() - left) / 3600.0 << " hours");

    // 99.9% of the miners leave: slow for days, but the chain recovers.
    const int64_t gone{chain.blocks.back().GetBlockTime()};
    BOOST_CHECK_CLOSE(chain.Mine(400, 64e3), 300.0, 1.0);
    BOOST_TEST_MESSAGE("400 blocks after 99.9% of the miners left took " << (chain.blocks.back().GetBlockTime() - gone) / 86400.0 << " days");

    // At the easiest difficulty it stays there, and gets no easier.
    TestChain idle{chain.params};
    idle.Mine(100, 1.0);
    BOOST_CHECK_EQUAL(idle.Next(), limit);
}

BOOST_AUTO_TEST_CASE(launch_difficulty)
{
    // Like Bitcoin's difficulty 1, the easiest difficulty is sized for a small start.
    const auto params{CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus()};
    const uint32_t limit{UintToArith256(params.powLimit).GetCompact()};
    const double hashes{TestChain::Hashes(limit)};
    BOOST_CHECK_CLOSE(hashes, 4'194'304.0, 1.0);
    // One PC on 16 threads (measured: 9,730 hashes per second) needs about 7 minutes.
    BOOST_CHECK_CLOSE(hashes / 9730 / 60, 7.2, 2.0);

    // With fewer miners the blocks are slower, and the difficulty stays.
    TestChain chain{params};
    BOOST_CHECK_CLOSE(chain.Mine(100, 1000.0), hashes / 1000, 1.0);
    BOOST_CHECK_EQUAL(chain.Next(), limit);
}

BOOST_AUTO_TEST_CASE(fast_test_network)
{
    // The main network never has the faster rules of the test network.
    const auto main{CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus()};
    BOOST_CHECK_EQUAL(main.nFastHeight, std::numeric_limits<int>::max());
    BOOST_CHECK_EQUAL(main.SpacingAt(10'000'000), 300);
    BOOST_CHECK_EQUAL(main.MaturityAt(10'000'000), 100);

    // From five minutes to one minute, without a wild difficulty on the way.
    Consensus::Params params{main};
    params.nFastHeight = 201;
    TestChain chain{params};
    BOOST_CHECK_CLOSE(chain.Mine(200, 1e6), 300.0, 1.0);
    for (int i{0}; i < 150; ++i) {
        const double seconds{chain.Mine(1, 1e6)};
        BOOST_CHECK(seconds > 25 && seconds < 200);
    }
    BOOST_CHECK_CLOSE(chain.Mine(200, 1e6), 60.0, 3.0);

    // Ten blocks pay the bonus, then the subsidy goes on as if they had been normal blocks.
    BOOST_CHECK_EQUAL(GetBlockSubsidy(200, params), GetBlockSubsidy(200, main));
    CAmount sum{0};
    for (int h{1}; h <= 230; ++h) {
        const bool bonus{h >= 201 && h <= 210};
        BOOST_CHECK_EQUAL(GetBlockSubsidy(h, params), bonus ? 10'000 * COIN : GetBlockSubsidy(h, main));
        sum += GetBlockSubsidy(h, params);
        BOOST_CHECK_EQUAL(GetMinedSupply(h, params), sum);
    }
    BOOST_CHECK_EQUAL(params.MaturityAt(200), 100);
    BOOST_CHECK_EQUAL(params.MaturityAt(201), 10);

    // Back to five minutes: the difficulty follows, and a coin that can be spent stays so.
    params.nFastEndHeight = 551;
    BOOST_CHECK_EQUAL(params.SpacingAt(550), 60);
    BOOST_CHECK_EQUAL(params.SpacingAt(551), 300);
    TestChain back{params};
    back.Mine(550, 1e6);
    for (int i{0}; i < 150; ++i) {
        const double seconds{back.Mine(1, 1e6)};
        BOOST_CHECK(seconds > 55 && seconds < 700);
    }
    BOOST_CHECK_CLOSE(back.Mine(200, 1e6), 300.0, 3.0);
    BOOST_CHECK_EQUAL(params.MaturityAt(550), 10);
    for (int h{550}; h < 700; ++h) BOOST_CHECK(params.MaturityAt(h + 1) - params.MaturityAt(h) <= 1);
    BOOST_CHECK_EQUAL(params.MaturityAt(640), 99);
    BOOST_CHECK_EQUAL(params.MaturityAt(641), 100);
    BOOST_CHECK_EQUAL(params.MaturityAt(10'000), 100);
}

BOOST_AUTO_TEST_CASE(difficulty_bad_timestamps)
{
    const auto params{CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus()};
    TestChain chain{params};
    chain.Mine(200, 1e6);
    const double honest{TestChain::Hashes(chain.Next())};

    // Every other block claims the latest time that is allowed.
    TestChain future{params};
    future.Mine(200, 1e6);
    int64_t clock{future.blocks.back().GetBlockTime()};
    for (int i{0}; i < 300; ++i) {
        const uint32_t bits{future.Next()};
        clock += std::llround(TestChain::Hashes(bits) / 1e6);
        future.Add(clock + (i % 2 ? MAX_FUTURE_BLOCK_TIME : 0), bits);
    }
    BOOST_CHECK_GT(TestChain::Hashes(future.Next()), honest * 0.7);
    BOOST_CHECK_LT(TestChain::Hashes(future.Next()), honest * 1.5);

    // Random times, also going back, never leave the permitted range.
    for (int i{0}; i < 2000; ++i) {
        const uint32_t bits{chain.Next()};
        BOOST_REQUIRE(PermittedDifficultyTransition(params, 1, chain.blocks.back().nBits, bits));
        chain.Add(chain.blocks.back().GetBlockTime() - 2000 + m_rng.randrange(5000), bits);
    }
}

BOOST_AUTO_TEST_CASE(difficulty_transition_limits)
{
    const auto params{CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus()};
    const uint32_t old_bits{0x1c100000};
    BOOST_CHECK(PermittedDifficultyTransition(params, 1, old_bits, 0x1c200000));
    BOOST_CHECK(!PermittedDifficultyTransition(params, 1, old_bits, 0x1c200001));
    BOOST_CHECK(PermittedDifficultyTransition(params, 1, old_bits, 0x1c080000));
    BOOST_CHECK(!PermittedDifficultyTransition(params, 1, old_bits, 0x1c07ffff));
    const uint32_t limit{UintToArith256(params.powLimit).GetCompact()};
    BOOST_CHECK(PermittedDifficultyTransition(params, 1, limit, limit));
    BOOST_CHECK(!PermittedDifficultyTransition(params, 1, limit, 0x1f01ffff));
}

BOOST_AUTO_TEST_CASE(randomx_proof_of_work)
{
    const auto params{CreateChainParams(ArgsManager{}, ChainType::REGTEST)->GetConsensus()};
    BOOST_REQUIRE(params.fPowRandomX);
    for (const auto chain : {ChainType::MAIN, ChainType::TESTNET, ChainType::TESTNET4, ChainType::SIGNET}) {
        BOOST_CHECK(CreateChainParams(*m_node.args, chain)->GetConsensus().fPowRandomX);
    }

    CBlockHeader header;
    header.nVersion = 4;
    header.nTime = 1'700'000'000;
    header.nBits = 0x207fffff;
    uint64_t tries{1000};
    BOOST_REQUIRE(FindProofOfWork(header, params, tries, [] { return false; }));
    BOOST_CHECK_EQUAL(header.hashRandomX, ComputeRandomXHash(header));
    BOOST_CHECK(CheckHeaderProofOfWork(header, params));
    BOOST_CHECK(CheckHeaderProofOfWork(header, params)); // now remembered

    // A made-up hash can pass the cheap check, but not the full one.
    CBlockHeader fake{header};
    do {
        fake.hashRandomX = m_rng.rand256();
    } while (!CheckHeaderCommitment(fake, params));
    BOOST_CHECK(!CheckHeaderProofOfWork(fake, params));
    fake.hashRandomX.SetNull();
    BOOST_CHECK(!CheckHeaderProofOfWork(fake, params));

    // Only the 80 bytes before the hash are its input, and all of them count.
    CBlockHeader changed{header};
    changed.hashMerkleRoot = uint256::ONE;
    BOOST_CHECK(ComputeRandomXHash(changed) != header.hashRandomX);

    // The key changes with the time span, not within it.
    const uint32_t start{uint32_t(header.nTime / RANDOMX_KEY_SPAN * RANDOMX_KEY_SPAN)};
    BOOST_CHECK_EQUAL(GetRandomXKey(start), GetRandomXKey(start + RANDOMX_KEY_SPAN - 1));
    BOOST_CHECK(GetRandomXKey(start) != GetRandomXKey(start + RANDOMX_KEY_SPAN));

    // Many at once, with a bad one in the middle.
    std::vector<CBlockHeader> headers(20, header);
    for (size_t i{0}; i < headers.size(); ++i) {
        headers[i].nTime += i;
        headers[i].nNonce = 0;
        tries = 1000;
        BOOST_REQUIRE(FindProofOfWork(headers[i], params, tries, [] { return false; }));
    }
    headers[12] = fake;
    std::vector<const CBlockHeader*> pointers;
    for (const auto& h : headers) pointers.push_back(&h);
    PrecheckHeadersProofOfWork(pointers, params);
    for (size_t i{0}; i < headers.size(); ++i) BOOST_CHECK_EQUAL(CheckHeaderProofOfWork(headers[i], params), i != 12);
}

BOOST_AUTO_TEST_CASE(CheckProofOfWork_test_negative_target)
{
    const auto consensus = CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus();
    uint256 hash;
    unsigned int nBits;
    nBits = UintToArith256(consensus.powLimit).GetCompact(true);
    hash = uint256{1};
    BOOST_CHECK(!CheckProofOfWork(hash, nBits, consensus));
}

BOOST_AUTO_TEST_CASE(CheckProofOfWork_test_overflow_target)
{
    const auto consensus = CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus();
    uint256 hash;
    unsigned int nBits{~0x00800000U};
    hash = uint256{1};
    BOOST_CHECK(!CheckProofOfWork(hash, nBits, consensus));
}

BOOST_AUTO_TEST_CASE(CheckProofOfWork_test_too_easy_target)
{
    const auto consensus = CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus();
    uint256 hash;
    unsigned int nBits;
    arith_uint256 nBits_arith = UintToArith256(consensus.powLimit);
    nBits_arith *= 2;
    nBits = nBits_arith.GetCompact();
    hash = uint256{1};
    BOOST_CHECK(!CheckProofOfWork(hash, nBits, consensus));
}

BOOST_AUTO_TEST_CASE(CheckProofOfWork_test_biger_hash_than_target)
{
    const auto consensus = CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus();
    uint256 hash;
    unsigned int nBits;
    arith_uint256 hash_arith = UintToArith256(consensus.powLimit);
    nBits = hash_arith.GetCompact();
    hash_arith *= 2; // hash > nBits
    hash = ArithToUint256(hash_arith);
    BOOST_CHECK(!CheckProofOfWork(hash, nBits, consensus));
}

BOOST_AUTO_TEST_CASE(CheckProofOfWork_test_zero_target)
{
    const auto consensus = CreateChainParams(*m_node.args, ChainType::MAIN)->GetConsensus();
    uint256 hash;
    unsigned int nBits;
    arith_uint256 hash_arith{0};
    nBits = hash_arith.GetCompact();
    hash = ArithToUint256(hash_arith);
    BOOST_CHECK(!CheckProofOfWork(hash, nBits, consensus));
}

BOOST_AUTO_TEST_CASE(GetBlockProofEquivalentTime_test)
{
    const auto chainParams = CreateChainParams(*m_node.args, ChainType::MAIN);
    std::vector<CBlockIndex> blocks(10000);
    for (int i = 0; i < 10000; i++) {
        blocks[i].pprev = i ? &blocks[i - 1] : nullptr;
        blocks[i].nHeight = i;
        blocks[i].nTime = 1269211443 + i * chainParams->GetConsensus().nPowTargetSpacing;
        blocks[i].nBits = 0x207fffff; /* target 0x7fffff000... */
        blocks[i].nChainWork = i ? blocks[i - 1].nChainWork + GetBlockProof(blocks[i - 1]) : arith_uint256(0);
    }

    for (int j = 0; j < 1000; j++) {
        CBlockIndex *p1 = &blocks[m_rng.randrange(10000)];
        CBlockIndex *p2 = &blocks[m_rng.randrange(10000)];
        CBlockIndex *p3 = &blocks[m_rng.randrange(10000)];

        int64_t tdiff = GetBlockProofEquivalentTime(*p1, *p2, *p3, chainParams->GetConsensus());
        BOOST_CHECK_EQUAL(tdiff, p1->GetBlockTime() - p2->GetBlockTime());
    }
}

void sanity_check_chainparams(const ArgsManager& args, ChainType chain_type)
{
    const auto chainParams = CreateChainParams(args, chain_type);
    const auto consensus = chainParams->GetConsensus();

    // hash genesis is correct
    BOOST_CHECK_EQUAL(consensus.hashGenesisBlock, chainParams->GenesisBlock().GetHash());

    // target timespan is an even multiple of spacing
    BOOST_CHECK_EQUAL(consensus.nPowTargetTimespan % consensus.nPowTargetSpacing, 0);

    // genesis nBits is positive, doesn't overflow and is lower than powLimit
    arith_uint256 pow_compact;
    bool neg, over;
    pow_compact.SetCompact(chainParams->GenesisBlock().nBits, &neg, &over);
    BOOST_CHECK(!neg);
    BOOST_CHECK(pow_compact != 0);
    BOOST_CHECK(!over);
    BOOST_CHECK(UintToArith256(consensus.powLimit) >= pow_compact);

    // The sum in GetNextWorkRequired must not overflow.
    if (!consensus.fPowNoRetargeting) {
        BOOST_CHECK(UintToArith256(consensus.powLimit) < ~arith_uint256{} / arith_uint256{DIFFICULTY_WINDOW});
    }
}

BOOST_AUTO_TEST_CASE(ChainParams_MAIN_sanity)
{
    sanity_check_chainparams(*m_node.args, ChainType::MAIN);
}

BOOST_AUTO_TEST_CASE(ChainParams_REGTEST_sanity)
{
    sanity_check_chainparams(*m_node.args, ChainType::REGTEST);
}

BOOST_AUTO_TEST_CASE(ChainParams_TESTNET_sanity)
{
    sanity_check_chainparams(*m_node.args, ChainType::TESTNET);
}

BOOST_AUTO_TEST_CASE(ChainParams_TESTNET4_sanity)
{
    sanity_check_chainparams(*m_node.args, ChainType::TESTNET4);
}

BOOST_AUTO_TEST_CASE(ChainParams_SIGNET_sanity)
{
    sanity_check_chainparams(*m_node.args, ChainType::SIGNET);
}

BOOST_AUTO_TEST_SUITE_END()
