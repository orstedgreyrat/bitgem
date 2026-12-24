// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/consensus/balances.h>
#include <bitgem/mining/pow_randomx.h>
#include <chainparams.h>
#include <coins.h>
#include <consensus/params.h>
#include <node/miner.h>
#include <test/util/setup_common.h>
#include <validation.h>

#include <boost/test/unit_test.hpp>

BOOST_FIXTURE_TEST_SUITE(balances_tests, BasicTestingSetup)

BOOST_AUTO_TEST_CASE(which_list_a_node_keeps)
{
    const auto& p{CreateChainParams(ArgsManager{}, ChainType::MAIN)->GetConsensus()};
    BOOST_CHECK_EQUAL(p.nBalanceListInterval, 8640);
    BOOST_CHECK_EQUAL(p.nKeepBlocks, 105120);
    BOOST_CHECK(gembal::HasCommitment(8640, p) && !gembal::HasCommitment(8639, p) && !gembal::HasCommitment(0, p));
    BOOST_CHECK(gembal::IsBase(8639, p) && gembal::IsBase(17279, p) && !gembal::IsBase(8640, p));
    // Nothing is a year deep during the first year.
    BOOST_CHECK_EQUAL(gembal::KeepFrom(105120 + 8638, p), -1);
    // Then the newest list at least a year deep, and blocks from it on.
    BOOST_CHECK_EQUAL(gembal::KeepFrom(105120 + 8639, p), 8639);
    BOOST_CHECK_EQUAL(gembal::KeepFrom(105120 + 17278, p), 8639);
    BOOST_CHECK_EQUAL(gembal::KeepFrom(105120 + 17279, p), 17279);
}

BOOST_AUTO_TEST_CASE(the_commitment_output)
{
    const uint256 c{uint256::ONE};
    CMutableTransaction tx;
    tx.vout.emplace_back(0, CScript() << OP_RETURN << std::vector<unsigned char>{'G', 'E', 'M', 'X'});
    BOOST_CHECK(!gembal::FindCommitment(CTransaction{tx}));
    tx.vout.emplace_back(0, gembal::CommitmentScript(c));
    BOOST_CHECK(gembal::FindCommitment(CTransaction{tx}) == c);
    // The ledger is part of it: another ledger, another commitment.
    gemfinal::Ledger a, b;
    b.AddUnminted(1);
    BOOST_CHECK(gembal::Commitment(c, a) != gembal::Commitment(c, b));
}

BOOST_AUTO_TEST_CASE(a_ledger_is_saved_whole)
{
    gemfinal::Ledger a;
    const uint256 validator{uint256::ONE}, owner{uint256{2}}, bond{uint256{3}}, ticket{uint256{4}};
    BOOST_REQUIRE(a.AddValidator(validator, owner, bond, gemfinal::MIN_BOND, 500, 10, 10 + gemfinal::MIN_BOND_LOCK));
    BOOST_REQUIRE(a.AddTicket(ticket, owner, 3 * gemfinal::TICKET_PRICE, gemfinal::Lock::DAYS_30, 11, 11 + 8640, validator));
    a.Prepare(12 + gemfinal::WAIT_BLOCKS);
    a.AddUnminted(7);
    DataStream s;
    s << a;
    gemfinal::Ledger b;
    s >> b;
    DataStream again;
    again << b;
    DataStream first;
    first << a;
    BOOST_CHECK(std::ranges::equal(first, again));
    BOOST_CHECK_EQUAL(b.Unminted(), 7);
    BOOST_REQUIRE(b.GetTicket(ticket));
    BOOST_CHECK_EQUAL(b.GetTicket(ticket)->amount, 3 * gemfinal::TICKET_PRICE);
    BOOST_CHECK_EQUAL(b.CountedWeight(validator), a.CountedWeight(validator));
    BOOST_CHECK(gembal::Commitment(uint256::ONE, a) == gembal::Commitment(uint256::ONE, b));
}

BOOST_AUTO_TEST_SUITE_END()

struct BalanceListSetup : public TestChain100Setup {
    BalanceListSetup() : TestChain100Setup{ChainType::REGTEST, {.extra_args = {"-balancelistinterval=110"}}} {}
};

BOOST_FIXTURE_TEST_SUITE(balances_node_tests, BalanceListSetup)

BOOST_AUTO_TEST_CASE(block_110_commits_to_the_list_of_block_109)
{
    // The 100 blocks of the setup come before the first list; the list of block 109 is the first.
    const CScript pay{CScript() << OP_TRUE};
    for (int i = 0; i < 9; ++i) CreateAndProcessBlock({}, pay); // tip at 109, a base
    const CBlockIndex* base{WITH_LOCK(::cs_main, return m_node.chainman->ActiveTip())};
    BOOST_REQUIRE_EQUAL(base->nHeight, 109);

    // A block 110 that commits to nothing, or to something else, is refused.
    auto with = [&](std::optional<uint256> commitment) {
        CBlock b = CreateBlock({}, pay);
        CMutableTransaction coinbase{*b.vtx[0]};
        std::erase_if(coinbase.vout, [](const CTxOut& o) { CMutableTransaction one; one.vout = {o}; return gembal::FindCommitment(CTransaction{one}).has_value(); });
        if (commitment) coinbase.vout.emplace_back(0, gembal::CommitmentScript(*commitment));
        b.vtx[0] = MakeTransactionRef(coinbase);
        node::RegenerateCommitments(b, *m_node.chainman);
        while (!CheckHeaderProofOfWork(b, m_node.chainman->GetConsensus())) ++b.nNonce;
        return b;
    };
    const CBlock good = CreateBlock({}, pay);
    const std::optional<uint256> right{gembal::FindCommitment(*good.vtx[0])};
    BOOST_REQUIRE(right);
    for (const CBlock& bad : {with(std::nullopt), with(uint256::ONE)}) {
        const BlockValidationState state{WITH_LOCK(::cs_main, return TestBlockValidity(m_node.chainman->ActiveChainstate(), bad, /*check_pow=*/true, /*check_merkle_root=*/true))};
        BOOST_CHECK(!state.IsValid());
        BOOST_CHECK_EQUAL(state.GetRejectReason(), "bad-balance-commitment");
    }
    BOOST_CHECK(m_node.chainman->ProcessNewBlock(std::make_shared<const CBlock>(good), true, true, nullptr));
    BOOST_CHECK_EQUAL(WITH_LOCK(::cs_main, return m_node.chainman->ActiveHeight()), 110);

    // The list of block 109 is on disk and gives the same commitment; its coins are the coins of that block.
    const fs::path path{gembal::ListPath(BalanceListDir(*m_node.chainman), 109, base->GetBlockHash())};
    BOOST_REQUIRE(fs::exists(path));
    uint64_t coins{0};
    CAmount total{0};
    const auto info{gembal::ReadList(path, [&](const COutPoint&, const Coin& c) { ++coins; total += c.out.nValue; return true; })};
    BOOST_REQUIRE(info);
    BOOST_CHECK(info->commitment == *right);
    BOOST_CHECK_EQUAL(info->base_height, 109);
    BOOST_CHECK_EQUAL(coins, info->coins);
    BOOST_CHECK_EQUAL(coins, 109U); // one coinbase output per block; the genesis block pays nothing
    BOOST_CHECK_EQUAL(total, GetMinedSupply(109, Params().GetConsensus()) - GetMinedSupply(0, Params().GetConsensus()));
}

BOOST_AUTO_TEST_SUITE_END()
