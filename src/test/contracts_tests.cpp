// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Contract calls inside blocks (bitgem/evm/calls.h, bitgem/evm/store.h): GEM move into an
// account, a call pays its gas, a withdrawal comes out in the settlement, the header carries
// the state root, and a reorganization takes it all back.

#include <bitgem/crypto/mldsa.h>
#include <bitgem/evm/calls.h>
#include <bitgem/evm/root.h>
#include <bitgem/evm/store.h>
#include <chainparams.h>
#include <consensus/validation.h>
#include <crypto/sha256.h>
#include <hash.h>
#include <node/miner.h>
#include <primitives/transaction.h>
#include <script/interpreter.h>
#include <test/util/setup_common.h>
#include <validation.h>

#include <boost/test/unit_test.hpp>

#include <array>
#include <cstring>
#include <vector>

namespace {

struct Key {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> sec;
};

Key MakeKey(unsigned char n)
{
    Key k;
    std::array<unsigned char, mldsa44::SEED_SIZE> seed{};
    seed[0] = n;
    BOOST_REQUIRE(mldsa44::KeyPairFromSeed(seed, k.pub, k.sec));
    return k;
}

std::vector<unsigned char> KeyHash(const Key& k)
{
    std::vector<unsigned char> h(CSHA256::OUTPUT_SIZE);
    CSHA256().Write(k.pub.data(), k.pub.size()).Finalize(h.data());
    return h;
}

CScript KeyScript(const Key& k) { return CScript() << OP_2 << KeyHash(k); }

CScript CallScript(const gemevm::address& to) { return CScript() << OP_4 << std::vector<unsigned char>(to.bytes, to.bytes + 20); }

/** Sign the only input, which spends `spent`, with the call item `call` in the witness. */
void SignCall(CMutableTransaction& tx, const CTxOut& spent, const Key& k, const std::vector<unsigned char>& call)
{
    PrecomputedTransactionData txdata;
    txdata.Init(tx, std::vector<CTxOut>{spent}, /*force=*/true);
    ScriptExecutionData execdata;
    execdata.m_annex_init = true;
    execdata.m_annex_present = true;
    execdata.m_annex_hash = (HashWriter{} << call).GetSHA256();
    uint256 sighash;
    BOOST_REQUIRE(SignatureHashSchnorr(sighash, execdata, tx, 0, SIGHASH_DEFAULT, SigVersion::WITNESS_V2_MLDSA, txdata, MissingDataBehavior::FAIL));
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random{};
    std::array<unsigned char, mldsa44::SIGNATURE_SIZE> sig;
    BOOST_REQUIRE(mldsa44::Sign(sig, sighash, k.sec, random));
    tx.vin[0].scriptWitness = CScriptWitness{std::vector<std::vector<unsigned char>>{{sig.begin(), sig.end()}, {k.pub.begin(), k.pub.end()}, call}};
}

} // namespace

BOOST_FIXTURE_TEST_SUITE(contracts_node_tests, TestChain100Setup)

BOOST_AUTO_TEST_CASE(gem_go_into_an_account_and_come_out_in_the_settlement)
{
    ChainstateManager& chainman{*m_node.chainman};
    gemevm::Accounts& accounts{gemevm::NodeAccounts()};
    const CScript coinbase_script{CScript() << ToByteVector(coinbaseKey.GetPubKey()) << OP_CHECKSIG};
    const Key k{MakeKey(21)};
    const gemevm::address me{gemevm::AccountOf(k.pub)};

    // An empty state has the root of the genesis block.
    BOOST_CHECK(WITH_LOCK(::cs_main, return chainman.ActiveChain().Tip()->hashStateRoot) == gemevm::EmptyStateRoot());

    // Coins to the key.
    const CMutableTransaction fund{CreateValidMempoolTransaction(m_coinbase_txns[0], 0, 1, coinbaseKey, KeyScript(k), 49 * COIN, /*submit=*/false)};
    CreateAndProcessBlock({fund}, coinbase_script);

    // 10 GEM into the key's own account, with 100,000 gas at 1 ors.
    const CAmount fee{200'000};
    CMutableTransaction in;
    in.version = 2;
    in.vin.emplace_back(COutPoint{fund.GetHash(), 0});
    in.vout.emplace_back(10 * COIN, CallScript(me));
    in.vout.emplace_back(39 * COIN - fee, KeyScript(k));
    SignCall(in, fund.vout[0], k, gemevm::CallItem(100'000, 1, 0, {}));
    const uint256 before_in{WITH_LOCK(::cs_main, return chainman.ActiveChain().Tip()->GetBlockHash())};
    const CBlock block_in{CreateAndProcessBlock({in}, coinbase_script)};
    {
        LOCK(::cs_main);
        BOOST_REQUIRE(chainman.ActiveChain().Tip()->GetBlockHash() == block_in.GetHash());
        // The call output is not a coin, the change is.
        BOOST_CHECK(!chainman.ActiveChainstate().CoinsTip().HaveCoin(COutPoint{in.GetHash(), 0}));
        BOOST_CHECK(chainman.ActiveChainstate().CoinsTip().HaveCoin(COutPoint{in.GetHash(), 1}));
        // 10 GEM less the deposit of a new account, plus the gas it did not use (21,000 of 100,000).
        BOOST_CHECK_EQUAL(accounts.state.Balance(me), 10 * COIN - gemevm::ACCOUNT_BYTES * gemevm::DEPOSIT_PER_BYTE + 79'000);
        BOOST_CHECK_EQUAL(accounts.state.Deposits(), gemevm::ACCOUNT_BYTES * gemevm::DEPOSIT_PER_BYTE);
        BOOST_CHECK(block_in.hashStateRoot != gemevm::EmptyStateRoot());
        BOOST_CHECK(block_in.hashStateRoot == accounts.state.Root());
        BOOST_CHECK(accounts.best == block_in.GetHash());
    }

    const auto saved_accounts{WITH_LOCK(::cs_main, return accounts.state.Accounts())};
    const CAmount saved_deposits{WITH_LOCK(::cs_main, return accounts.state.Deposits())};
    // 5 GEM out of the account, to the key's plain address.
    CMutableTransaction out;
    out.version = 2;
    out.vin.emplace_back(COutPoint{in.GetHash(), 1});
    out.vout.emplace_back(0, CallScript(gemevm::WITHDRAW));
    out.vout.emplace_back(in.vout[1].nValue - fee, KeyScript(k));
    std::vector<uint8_t> to{2};
    const auto program{KeyHash(k)};
    to.insert(to.end(), program.begin(), program.end());
    SignCall(out, in.vout[1], k, gemevm::CallItem(100'000, 1, 5 * COIN, to));
    const CBlock block_out{CreateAndProcessBlock({out}, coinbase_script)};
    const CAmount after_in{WITH_LOCK(::cs_main, return accounts.state.Balance(me))};
    {
        LOCK(::cs_main);
        BOOST_REQUIRE(chainman.ActiveChain().Tip()->GetBlockHash() == block_out.GetHash());
        BOOST_REQUIRE_EQUAL(block_out.vtx.size(), 3U);
        BOOST_REQUIRE(gemevm::IsSettlement(*block_out.vtx[1]));
        BOOST_CHECK(block_out.vtx[1]->vout[0] == CTxOut(5 * COIN, KeyScript(k)));
        BOOST_CHECK(chainman.ActiveChainstate().CoinsTip().HaveCoin(COutPoint{block_out.vtx[1]->GetHash(), 0}));
        BOOST_CHECK(block_out.hashStateRoot == accounts.state.Root());
    }

    // A block that claims another root is not valid.
    {
        CBlock bad{CreateBlock({}, coinbase_script)};
        bad.hashStateRoot = uint256::ONE;
        LOCK(::cs_main);
        const BlockValidationState state{TestBlockValidity(chainman.ActiveChainstate(), bad, /*check_pow=*/false, /*check_merkle_root=*/false)};
        BOOST_CHECK_EQUAL(state.GetRejectReason(), "bad-state-root");
        BOOST_CHECK_EQUAL(accounts.state.Balance(me), after_in); // the check left the state as it was
    }

    // Taking only the last block away gives the state, and the root, of the block before.
    {
        BlockValidationState state;
        CBlockIndex* last{WITH_LOCK(::cs_main, return chainman.m_blockman.LookupBlockIndex(block_out.GetHash()))};
        BOOST_REQUIRE(chainman.ActiveChainstate().InvalidateBlock(state, last));
        LOCK(::cs_main);
        BOOST_CHECK(accounts.best == block_in.GetHash());
        BOOST_CHECK(accounts.state.Root() == block_in.hashStateRoot);
        BOOST_CHECK_EQUAL(accounts.state.Deposits(), saved_deposits);
        BOOST_CHECK_EQUAL(accounts.state.Accounts().size(), saved_accounts.size());
        for (const auto& [a, x] : saved_accounts) {
            const auto* now{accounts.state.Find(a)};
            BOOST_REQUIRE(now);
            BOOST_CHECK_EQUAL(now->balance, x.balance);
            BOOST_CHECK_EQUAL(now->nonce, x.nonce);
        }
        chainman.ActiveChainstate().ResetBlockFailureFlags(last);
        chainman.RecalculateBestHeader();
    }
    {
        BlockValidationState state;
        BOOST_REQUIRE(chainman.ActiveChainstate().ActivateBestChain(state));
        LOCK(::cs_main);
        BOOST_CHECK(chainman.ActiveChain().Tip()->GetBlockHash() == block_out.GetHash());
    }

    // A reorganization takes both blocks away again, and back.
    {
        BlockValidationState state;
        CBlockIndex* first{WITH_LOCK(::cs_main, return chainman.m_blockman.LookupBlockIndex(block_in.GetHash()))};
        BOOST_REQUIRE(chainman.ActiveChainstate().InvalidateBlock(state, first));
        LOCK(::cs_main);
        BOOST_CHECK(chainman.ActiveChain().Tip()->GetBlockHash() == before_in);
        BOOST_CHECK(accounts.best == before_in);
        BOOST_CHECK(accounts.state.Find(me) == nullptr);
        BOOST_CHECK_EQUAL(accounts.state.Deposits(), 0);
        BOOST_CHECK(accounts.state.Root() == gemevm::EmptyStateRoot());
        BOOST_CHECK(!chainman.ActiveChainstate().CoinsTip().HaveCoin(COutPoint{block_out.vtx[1]->GetHash(), 0}));
        chainman.ActiveChainstate().ResetBlockFailureFlags(first);
        chainman.RecalculateBestHeader();
    }
    BlockValidationState state;
    BOOST_REQUIRE(chainman.ActiveChainstate().ActivateBestChain(state));
    LOCK(::cs_main);
    BOOST_CHECK(chainman.ActiveChain().Tip()->GetBlockHash() == block_out.GetHash());
    BOOST_CHECK_EQUAL(accounts.state.Balance(me), after_in);
    BOOST_CHECK(accounts.state.Root() == block_out.hashStateRoot);
}

BOOST_AUTO_TEST_CASE(a_call_must_be_signed_and_paid)
{
    ChainstateManager& chainman{*m_node.chainman};
    const CScript coinbase_script{CScript() << ToByteVector(coinbaseKey.GetPubKey()) << OP_CHECKSIG};
    const Key k{MakeKey(22)};
    const CMutableTransaction fund{CreateValidMempoolTransaction(m_coinbase_txns[0], 0, 1, coinbaseKey, KeyScript(k), 49 * COIN, /*submit=*/false)};
    CreateAndProcessBlock({fund}, coinbase_script);

    const auto make{[&](CAmount fee, int64_t gas, bool tamper, CAmount gas_price = 1) {
        CMutableTransaction tx;
        tx.version = 2;
        tx.vin.emplace_back(COutPoint{fund.GetHash(), 0});
        tx.vout.emplace_back(COIN, CallScript(gemevm::AccountOf(k.pub)));
        tx.vout.emplace_back(48 * COIN - fee, KeyScript(k));
        SignCall(tx, fund.vout[0], k, gemevm::CallItem(gas, gas_price, 0, {}));
        if (tamper) {
            // Somebody changes the gas limit on the way: the signature no longer fits.
            std::vector<std::vector<unsigned char>> items;
            for (const auto item : tx.vin[0].scriptWitness) items.emplace_back(item.begin(), item.end());
            items[2] = gemevm::CallItem(gas + 1, 1, 0, {});
            tx.vin[0].scriptWitness = CScriptWitness{items};
        }
        return MakeTransactionRef(tx);
    }};
    const auto submit{[&](const CTransactionRef& tx) {
        LOCK(::cs_main);
        return chainman.ProcessTransaction(tx).m_state.GetRejectReason();
    }};
    BOOST_CHECK_EQUAL(submit(make(50'000, 100'000, false)), "bad-contract-fee");
    // Gas is never free.
    BOOST_CHECK_EQUAL(submit(make(200'000, 100'000, false, 0)), "bad-contract-call");
    BOOST_CHECK(submit(make(200'000, 100'000, true)).starts_with("mempool-script-verify-flag-failed"));
    BOOST_CHECK_EQUAL(submit(make(200'000, 100'000, false)), "");

    // A settlement never comes from the network.
    CMutableTransaction fake{*gemevm::BuildSettlement(200, {{2, {}, COIN}})};
    BOOST_CHECK_EQUAL(submit(MakeTransactionRef(fake)), "settlement");
}

BOOST_AUTO_TEST_SUITE_END()
