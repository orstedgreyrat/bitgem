// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/consensus/blocksize.h>
#include <chain.h>
#include <chainparams.h>
#include <node/miner.h>
#include <bitgem/mining/pow_randomx.h>
#include <consensus/params.h>
#include <primitives/block.h>
#include <script/script.h>
#include <test/util/setup_common.h>
#include <validation.h>

#include <boost/test/unit_test.hpp>

#include <deque>

namespace {
/** A chain of block index entries with the given sizes, without blocks. */
struct FakeChain {
    std::deque<uint256> hashes;
    std::deque<CBlockIndex> blocks;
    void Add(uint32_t size)
    {
        hashes.push_back(uint256{static_cast<uint8_t>(hashes.size() % 251 + 1)});
        // Each entry needs its own hash, or the limits of two chains would mix in the cache.
        hashes.back().data()[1] = static_cast<uint8_t>(hashes.size() >> 8);
        hashes.back().data()[2] = static_cast<uint8_t>(hashes.size() >> 16);
        hashes.back().data()[3] = static_cast<uint8_t>(salt);
        CBlockIndex& b = blocks.emplace_back();
        b.nHeight = blocks.size() - 1;
        b.nSize = size;
        b.phashBlock = &hashes.back();
        b.pprev = blocks.size() > 1 ? &blocks[blocks.size() - 2] : nullptr;
        b.BuildSkip();
    }
    void Add(int count, uint32_t size) { for (int i = 0; i < count; ++i) Add(size); }
    const CBlockIndex* Tip() const { return &blocks.back(); }
    int salt;
    explicit FakeChain(int s) : salt{s} {}
};

Consensus::Params Small()
{
    Consensus::Params p{CreateChainParams(ArgsManager{}, ChainType::REGTEST)->GetConsensus()};
    p.nBlockSizePeriod = 10;
    p.nBlockSizeStart = 1000;
    p.nBlockSizeMax = 1500;
    return p;
}
} // namespace

BOOST_FIXTURE_TEST_SUITE(blocksize_tests, BasicTestingSetup)

BOOST_AUTO_TEST_CASE(the_rules_of_the_design)
{
    const auto& main{CreateChainParams(ArgsManager{}, ChainType::MAIN)->GetConsensus()};
    BOOST_CHECK_EQUAL(main.nBlockSizePeriod, 25920);
    BOOST_CHECK_EQUAL(gemsize::Limit(nullptr, main), 2'000'000U);
    // At the fastest, 15 increases of 10% reach 8 MB (docs/DESIGN.md section 5).
    uint64_t limit{main.nBlockSizeStart};
    int steps{0};
    while (limit < main.nBlockSizeMax) { limit = gemsize::Next(limit, main.nBlockSizePeriod, main); ++steps; }
    BOOST_CHECK_EQUAL(steps, 15);
    BOOST_CHECK_EQUAL(limit, 8'000'000U);
    BOOST_CHECK_EQUAL(gemsize::Next(limit, main.nBlockSizePeriod, main), 8'000'000U);
}

BOOST_AUTO_TEST_CASE(more_than_half_full_grows_by_a_tenth)
{
    const auto p{Small()};
    FakeChain c{1};
    c.Add(9, 0);
    BOOST_CHECK_EQUAL(gemsize::Limit(c.Tip(), p), 1000U); // still the first period
    FakeChain d{2};
    d.Add(4, 100);
    d.Add(6, 801); // 6 of 10 larger than 80%
    BOOST_CHECK_EQUAL(gemsize::Limit(d.Tip(), p), 1100U);
    FakeChain e{3};
    e.Add(5, 100);
    e.Add(5, 900); // exactly half is not more than half
    BOOST_CHECK_EQUAL(gemsize::Limit(e.Tip(), p), 1000U);
    FakeChain f{4};
    f.Add(10, 800); // exactly 80% is not larger than 80%
    BOOST_CHECK_EQUAL(gemsize::Limit(f.Tip(), p), 1000U);
}

BOOST_AUTO_TEST_CASE(it_stops_at_the_top_and_never_falls)
{
    const auto p{Small()};
    FakeChain c{5};
    const uint64_t expected[]{1100, 1210, 1331, 1464, 1500, 1500};
    for (uint64_t want : expected) {
        c.Add(10, 1500); // every block full
        BOOST_CHECK_EQUAL(gemsize::Limit(c.Tip(), p), want);
    }
    c.Add(10, 0); // an empty period
    BOOST_CHECK_EQUAL(gemsize::Limit(c.Tip(), p), 1500U);
    // The middle of a period has the limit of its period.
    c.Add(3, 0);
    BOOST_CHECK_EQUAL(gemsize::Limit(c.Tip(), p), 1500U);
}

BOOST_AUTO_TEST_SUITE_END()

BOOST_FIXTURE_TEST_SUITE(blocksize_node_tests, TestChain100Setup)

BOOST_AUTO_TEST_CASE(a_block_over_the_limit_is_refused)
{
    // Blocks are filled with an OP_RETURN output of the coinbase, which every node accepts.
    const CScript pay{CScript() << OP_TRUE};
    auto with = [&](size_t bytes) {
        CBlock b = CreateBlock({}, pay);
        CScript s;
        s << OP_RETURN;
        while (s.size() + 500 < bytes) s << std::vector<unsigned char>(495, 0x42);
        CMutableTransaction coinbase{*b.vtx[0]};
        coinbase.vout.emplace_back(0, s);
        b.vtx[0] = MakeTransactionRef(coinbase);
        node::RegenerateCommitments(b, *m_node.chainman);
        while (!CheckHeaderProofOfWork(b, m_node.chainman->GetConsensus())) ++b.nNonce;
        return b;
    };
    const int height = WITH_LOCK(::cs_main, return m_node.chainman->ActiveHeight());
    const CBlock big = with(2'001'000);
    BOOST_CHECK_GT(::GetSerializeSize(TX_WITH_WITNESS(big)), 2'000'000U);
    BOOST_CHECK(!m_node.chainman->ProcessNewBlock(std::make_shared<const CBlock>(big), true, true, nullptr));
    BOOST_CHECK_EQUAL(WITH_LOCK(::cs_main, return m_node.chainman->ActiveHeight()), height);
    const CBlock fits = with(1'990'000);
    BOOST_CHECK(m_node.chainman->ProcessNewBlock(std::make_shared<const CBlock>(fits), true, true, nullptr));
    BOOST_CHECK_EQUAL(WITH_LOCK(::cs_main, return m_node.chainman->ActiveHeight()), height + 1);
    // Its size is kept for the next periods.
    BOOST_CHECK_EQUAL(WITH_LOCK(::cs_main, return m_node.chainman->ActiveTip()->nSize), ::GetSerializeSize(TX_WITH_WITNESS(fits)));
}

BOOST_AUTO_TEST_SUITE_END()
