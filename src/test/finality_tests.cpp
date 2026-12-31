// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Final blocks sealed by validators (docs/FINALITY.md): weights, seals,
// rewards, that no GEM is ever burnt, the records in blocks, and the node's
// rules on regtest.

#include <bitgem/crypto/mldsa.h>
#include <bitgem/evm/calls.h>
#include <bitgem/finality/chain.h>
#include <bitgem/finality/finality.h>
#include <bitgem/mining/pow_randomx.h>
#include <chainparams.h>
#include <consensus/validation.h>
#include <node/miner.h>
#include <pow.h>
#include <test/util/setup_common.h>
#include <validation.h>

#include <boost/test/unit_test.hpp>

#include <algorithm>
#include <array>
#include <vector>

using namespace gemfinal;

namespace {

struct Key {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> sec;
    Id id;
};

Key MakeKey(unsigned char n)
{
    Key k;
    std::array<unsigned char, mldsa44::SEED_SIZE> seed{};
    seed.fill(n);
    BOOST_REQUIRE(mldsa44::KeyPairFromSeed(seed, k.pub, k.sec));
    k.id = KeyHash(k.pub);
    return k;
}

std::vector<unsigned char> Sign(const Key& k, const std::vector<unsigned char>& message)
{
    std::vector<unsigned char> sig(mldsa44::SIGNATURE_SIZE);
    const std::array<unsigned char, mldsa44::RANDOM_SIZE> rnd{};
    BOOST_REQUIRE(mldsa44::Sign(std::span<unsigned char, mldsa44::SIGNATURE_SIZE>{sig.data(), sig.size()}, message, k.sec, rnd));
    return sig;
}

std::vector<unsigned char> Seal(const Key& k, int height, const uint256& hash) { return Sign(k, SealMessage(height, hash)); }

Id Num(unsigned char n)
{
    Id id;
    id.begin()[0] = n;
    id.begin()[1] = 0xee;
    return id;
}

constexpr int H{300};                        // first checkpoint after the waiting day
constexpr int BOND_END{20000};
constexpr CAmount MINED{1'000'000 * COIN};   // 5% of it is 50,000 GEM
constexpr CAmount REWARD{87 * COIN};
const uint256 OWNER{Num(0x77)};

/** Three validators; 1,000 tickets delegated to the first, 10 to each other one. */
struct Net {
    Ledger l;
    std::vector<Key> keys;
    Net()
    {
        for (unsigned char i = 1; i <= 3; ++i) {
            keys.push_back(MakeKey(i));
            BOOST_REQUIRE(l.AddValidator(keys.back().id, OWNER, Num(100 + i), MIN_BOND, 1000, 0, BOND_END));
        }
        BOOST_REQUIRE(l.AddTicket(Num(1), OWNER, 1000 * TICKET_PRICE, Lock::DAYS_7, 0, LOCK_BLOCKS[0], keys[0].id));
        BOOST_REQUIRE(l.AddTicket(Num(2), OWNER, 10 * TICKET_PRICE, Lock::DAYS_7, 0, LOCK_BLOCKS[0], keys[1].id));
        BOOST_REQUIRE(l.AddTicket(Num(3), OWNER, 10 * TICKET_PRICE, Lock::MONTHS_6, 0, LOCK_BLOCKS[3], keys[2].id));
    }
    Ledger::SealResult Sign(size_t i, int h, const uint256& hash) { return l.AddSeal(h, hash, keys[i].pub, Seal(keys[i], h, hash)); }
};

const uint256 BLOCK_A{uint256::ONE};
const uint256 BLOCK_B{Num(2)};

} // namespace

BOOST_AUTO_TEST_SUITE(finality_tests)

BOOST_AUTO_TEST_CASE(two_thirds_make_a_block_final)
{
    Net n;
    BOOST_CHECK_EQUAL(n.l.Prepare(H).size(), 3U);
    BOOST_CHECK(n.l.Started(MINED));
    // Weights: bonds 100 tickets each; the cap keeps every validator at 5%.
    BOOST_CHECK_EQUAL(n.l.TotalWeight(), 3 * 100 * 10 + 1000 * 10 + 10 * 10 + 10 * 30);
    for (size_t i = 0; i < 3; ++i) BOOST_CHECK_EQUAL(n.l.CountedWeight(n.keys[i].id), n.l.TotalWeight() * 5 / 100);

    BOOST_CHECK(n.Sign(0, H, BLOCK_A) == Ledger::SealResult::ACCEPTED);
    BOOST_CHECK(n.Sign(0, H, BLOCK_A) == Ledger::SealResult::DUPLICATE);
    BOOST_CHECK(n.l.AddSeal(H, BLOCK_A, n.keys[1].pub, Seal(n.keys[2], H, BLOCK_A)) == Ledger::SealResult::BAD_SIGNATURE);
    BOOST_CHECK(n.Sign(1, H + 1, BLOCK_A) == Ledger::SealResult::NOT_CHECKPOINT);
    BOOST_CHECK(n.Sign(1, H, BLOCK_A) == Ledger::SealResult::ACCEPTED);
    BOOST_CHECK(n.l.Finalize(H, BLOCK_A, REWARD, MINED) == BLOCK_A);
    BOOST_CHECK(n.l.FinalAt(H) == BLOCK_A);
    BOOST_CHECK_EQUAL(n.l.GetValidator(n.keys[2].id)->missed_count, 1);

    // Signers share the reward; the one that did not sign gets nothing.
    const CAmount v0 = n.l.GetValidator(n.keys[0].id)->earned, v1 = n.l.GetValidator(n.keys[1].id)->earned;
    const CAmount t1 = n.l.TicketReward(Num(1)), t2 = n.l.TicketReward(Num(2)), t3 = n.l.TicketReward(Num(3));
    BOOST_CHECK(v0 > 0 && v1 > 0 && t1 > 0 && t2 > 0);
    BOOST_CHECK_EQUAL(t3, 0);
    BOOST_CHECK_EQUAL(n.l.GetValidator(n.keys[2].id)->earned, 0);
    const CAmount all = v0 + v1 + t1 + t2 + n.l.Unminted();
    BOOST_CHECK(all <= REWARD && all >= REWARD - 10); // nothing extra is ever made
}

BOOST_AUTO_TEST_CASE(too_few_seals_or_too_little_stake_create_nothing)
{
    Net n;
    n.l.Prepare(H);
    BOOST_CHECK(n.Sign(0, H, BLOCK_A) == Ledger::SealResult::ACCEPTED);
    BOOST_CHECK(!n.l.Finalize(H, BLOCK_A, REWARD, MINED));
    BOOST_CHECK_EQUAL(n.l.Unminted(), REWARD);

    // Enough seals, but less than 5% of the mined GEM locked.
    n.l.Prepare(H + 12);
    BOOST_CHECK(!n.l.Started(100 * MINED));
    for (size_t i = 0; i < 3; ++i) n.Sign(i, H + 12, BLOCK_A);
    BOOST_CHECK(!n.l.Finalize(H + 12, BLOCK_A, REWARD, 100 * MINED));
    BOOST_CHECK_EQUAL(n.l.Unminted(), 2 * REWARD);

    // New stake waits a day; the rules on bonds and tickets.
    Ledger l;
    const Key k = MakeKey(9);
    BOOST_CHECK(l.AddValidator(k.id, OWNER, Num(50), MIN_BOND, 0, 100, BOND_END));
    BOOST_CHECK(l.Prepare(H).empty());
    BOOST_CHECK(!l.AddValidator(k.id, OWNER, Num(51), MIN_BOND, 0, 100, BOND_END));          // one bond per key
    BOOST_CHECK(!l.AddValidator(Num(8), OWNER, Num(52), MIN_BOND - 1, 0, 0, BOND_END));      // bond too small
    BOOST_CHECK(!l.AddValidator(Num(8), OWNER, Num(52), MIN_BOND, 1001, 0, BOND_END));       // commission over 10%
    BOOST_CHECK(!l.AddValidator(Num(8), OWNER, Num(52), MIN_BOND, 0, 0, MIN_BOND_LOCK - 1)); // locked under 30 days
    BOOST_CHECK(!l.AddTicket(Num(9), OWNER, TICKET_PRICE + 1, Lock::DAYS_7, 0, LOCK_BLOCKS[0], k.id)); // whole tickets
    BOOST_CHECK(!l.AddTicket(Num(9), OWNER, TICKET_PRICE, Lock::DAYS_30, 0, LOCK_BLOCKS[0], k.id));    // lock too short
}

BOOST_AUTO_TEST_CASE(signing_twice_burns_nothing)
{
    Net n;
    n.l.Prepare(H);
    for (size_t i = 0; i < 3; ++i) n.Sign(i, H, BLOCK_A);
    BOOST_CHECK(n.l.Finalize(H, BLOCK_A, REWARD, MINED));
    const CAmount ticket_reward = n.l.TicketReward(Num(1));
    const CAmount own = n.l.GetValidator(n.keys[0].id)->earned;
    BOOST_CHECK(ticket_reward > 0 && own > 0);

    const CAmount unminted = n.l.Unminted();
    n.l.Prepare(H + 12);
    BOOST_CHECK(n.Sign(0, H + 12, BLOCK_A) == Ledger::SealResult::ACCEPTED);
    BOOST_CHECK(n.Sign(0, H + 12, BLOCK_B) == Ledger::SealResult::SIGNED_TWICE);
    const Validator* v = n.l.GetValidator(n.keys[0].id);
    BOOST_CHECK(v->removed);
    BOOST_CHECK_EQUAL(v->earned, 0);                    // only the unpaid reward is lost
    BOOST_CHECK_EQUAL(n.l.Unminted(), unminted + own);  // it is simply never created
    BOOST_CHECK(n.Sign(0, H + 12, BLOCK_A) == Ledger::SealResult::NOT_ACTIVE);
    BOOST_CHECK(!n.l.AddValidator(n.keys[0].id, OWNER, Num(60), MIN_BOND, 0, H + 12, BOND_END)); // the key never seals again

    // The bond itself is an ordinary locked output: its GEM always come back.
    BOOST_CHECK_EQUAL(n.l.Release(Num(101), BOND_END - 1), 0);
    BOOST_CHECK_EQUAL(n.l.RewardOf(Num(101)), 0);

    // Its delegators lose nothing and can move on.
    n.l.Prepare(H + 24);
    BOOST_CHECK_EQUAL(n.l.TicketReward(Num(1)), ticket_reward);
    BOOST_CHECK(n.l.Delegate(Num(1), n.keys[1].id));
    n.l.Prepare(H + 36);
    BOOST_CHECK(n.l.GetTicket(Num(1))->counting);
    BOOST_CHECK_EQUAL(n.l.Release(Num(1), LOCK_BLOCKS[0] - 1), 0); // still locked
    BOOST_CHECK_EQUAL(n.l.Release(Num(1), LOCK_BLOCKS[0]), ticket_reward);
    BOOST_CHECK(!n.l.GetTicket(Num(1)));
}

BOOST_AUTO_TEST_CASE(seals_found_later_and_longer_locks)
{
    Net n;
    n.l.Prepare(H);
    const auto a = Seal(n.keys[2], H, BLOCK_A), b = Seal(n.keys[2], H, BLOCK_B);
    BOOST_CHECK(!n.l.ProveDoubleSeal(H, n.keys[2].pub, BLOCK_A, a, BLOCK_A, a, H + 5));
    BOOST_CHECK(!n.l.ProveDoubleSeal(H, n.keys[2].pub, BLOCK_A, a, BLOCK_B, b, H + RELEASE_BLOCKS + 1)); // too late
    BOOST_CHECK(n.l.ProveDoubleSeal(H, n.keys[2].pub, BLOCK_A, a, BLOCK_B, b, H + 100));
    BOOST_CHECK(n.l.GetValidator(n.keys[2].id)->removed);

    // Same validator, same number of tickets: a 6-month lock earns 3 times a 7-day lock.
    Net m;
    BOOST_CHECK(m.l.AddTicket(Num(4), OWNER, 10 * TICKET_PRICE, Lock::MONTHS_6, 0, LOCK_BLOCKS[3], m.keys[1].id));
    m.l.Prepare(H);
    for (size_t i = 0; i < 3; ++i) m.Sign(i, H, BLOCK_A);
    BOOST_CHECK(m.l.Finalize(H, BLOCK_A, REWARD, MINED));
    const CAmount short_lock = m.l.TicketReward(Num(2)), long_lock = m.l.TicketReward(Num(4));
    BOOST_CHECK(short_lock > 0);
    BOOST_CHECK(long_lock >= 3 * short_lock && long_lock <= 3 * short_lock + 3); // rounding down only
    BOOST_CHECK(m.l.WouldPassCap(m.keys[0].id, 1));
}

BOOST_AUTO_TEST_CASE(records_in_blocks)
{
    // A bond and a ticket written as in a transaction, then seals in later blocks.
    const Key v = MakeKey(5), owner_key = MakeKey(6);
    const uint256 owner = KeyHash(owner_key.pub);
    const int end = 1 + MIN_BOND_LOCK + 10;
    CMutableTransaction stake;
    stake.vout.emplace_back(MIN_BOND, LockOutput(end, owner));
    stake.vout.emplace_back(1000 * TICKET_PRICE, LockOutput(1 + LOCK_BLOCKS[0], owner));
    stake.vout.emplace_back(0, RecordOutput(BondRecord(0, 500, end, owner, v.pub, Sign(v, BondMessage(owner, 500, end)))));
    stake.vout.emplace_back(0, RecordOutput(TicketRecord(1, Lock::DAYS_7, v.id, 1 + LOCK_BLOCKS[0], owner)));
    // A bond the validator key did not accept, and a ticket whose output does not match, are ignored.
    stake.vout.emplace_back(MIN_BOND, LockOutput(end, owner));
    stake.vout.emplace_back(0, RecordOutput(BondRecord(4, 500, end, owner, owner_key.pub, Sign(v, BondMessage(owner, 500, end)))));
    stake.vout.emplace_back(0, RecordOutput(TicketRecord(4, Lock::DAYS_7, v.id, 1 + LOCK_BLOCKS[0], owner)));
    const CTransaction tx{stake};
    BOOST_CHECK(ReadRecord(tx.vout[2].scriptPubKey));
    BOOST_CHECK(!ReadRecord(tx.vout[0].scriptPubKey));

    auto hash_of = [](int h) { uint256 x; x.begin()[0] = static_cast<unsigned char>(h); x.begin()[1] = static_cast<unsigned char>(h >> 8); x.begin()[2] = 1; return x; };
    Ledger l;
    l.SetStartTickets(1);
    l.SetOpenBondHeight(1'000'000); // the first kind of bond
    CBlock empty;
    empty.vtx.push_back(MakeTransactionRef(CMutableTransaction{}));
    CBlock with_stake = empty;
    with_stake.vtx.push_back(MakeTransactionRef(tx));
    for (int h = 1; h <= H; ++h) {
        BeginBlock(l, h == 1 ? with_stake : empty, h, hash_of, 0, MINED);
        if (h == 1) ApplyTx(l, tx, {}, h);
        EndBlock(l, h);
    }
    BOOST_CHECK_EQUAL(l.Validators().size(), 1U);
    BOOST_REQUIRE_EQUAL(l.Active().size(), 1U);
    BOOST_CHECK(l.GetTicket(OutputId(COutPoint{tx.GetHash(), 1})));
    BOOST_CHECK(!l.GetTicket(OutputId(COutPoint{tx.GetHash(), 4})));

    // A seal for another block, and a seal for this chain's checkpoint block, in the next block.
    CMutableTransaction seal;
    seal.vout.emplace_back(0, RecordOutput(SealRecord(H, BLOCK_B, v.pub, Seal(v, H, BLOCK_B))));
    seal.vout.emplace_back(0, RecordOutput(SealRecord(H, hash_of(H), v.pub, Seal(v, H, hash_of(H)))));
    CBlock sealed = empty;
    sealed.vtx.push_back(MakeTransactionRef(seal));
    for (int h = H + 1; h <= H + CHECKPOINT_INTERVAL; ++h) {
        BeginBlock(l, h == H + 1 ? sealed : empty, h, hash_of, h == H + CHECKPOINT_INTERVAL ? REWARD : 0, MINED);
        EndBlock(l, h);
    }
    BOOST_CHECK(l.FinalAt(H) == hash_of(H));
    BOOST_CHECK(!l.GetValidator(v.id)->removed); // the seal for another block never counted

    // Spending the ticket after its lock releases its reward.
    const CAmount reward = l.RewardOf(OutputId(COutPoint{tx.GetHash(), 1}));
    BOOST_CHECK(reward > 0);
    CMutableTransaction spend;
    spend.vin.emplace_back(COutPoint{tx.GetHash(), 1});
    BOOST_CHECK_EQUAL(ApplyTx(l, CTransaction{spend}, {}, LOCK_BLOCKS[0] - 1), 0);
    BOOST_CHECK_EQUAL(ApplyTx(l, CTransaction{spend}, {}, 1 + LOCK_BLOCKS[0]), reward);
}

BOOST_AUTO_TEST_CASE(open_bonds)
{
    const Key v = MakeKey(5), other = MakeKey(6), owner_key = MakeKey(7);
    const uint256 owner = KeyHash(owner_key.pub);
    const std::vector<CTxOut> owned{{COIN, CScript() << OP_2 << std::vector<unsigned char>(owner.begin(), owner.end())}};
    auto bond = [&](const Key& k, uint8_t period, bool renew) { CMutableTransaction t; t.vin.emplace_back(COutPoint{Txid::FromUint256(k.id), period}); t.vout.emplace_back(MIN_BOND, LockOutput(0, owner)); t.vout.emplace_back(0, RecordOutput(OpenBondRecord(0, 500, period, renew, owner, uint256{8}, k.pub, Sign(k, OpenBondMessage(owner, uint256{8}, 500, period, renew))))); return CTransaction{t}; };
    auto order = [&](const Key& k, BondOrder o) { CMutableTransaction t; t.vout.emplace_back(0, RecordOutput(BondOrderRecord(k.id, o))); return CTransaction{t}; };
    auto spend = [&](const CTransaction& b) { CMutableTransaction t; t.vin.emplace_back(COutPoint{b.GetHash(), 0}); return CTransaction{t}; };
    const CTransaction b0 = bond(v, 0, true), b1 = bond(other, 2, false);
    const Id out0 = OutputId(COutPoint{b0.GetHash(), 0});
    Ledger l;
    l.SetOpenBondHeight(5);
    ApplyTx(l, b0, owned, 4);
    BOOST_CHECK(l.Validators().empty()); // too soon
    // Somebody else's address cannot be used: a bond needs a coin of its owner in the same transaction.
    const std::vector<CTxOut> foreign{{COIN, CScript() << OP_2 << std::vector<unsigned char>(other.id.begin(), other.id.end())}};
    ApplyTx(l, b0, {}, 10);
    ApplyTx(l, b0, foreign, 10);
    BOOST_CHECK(l.Validators().empty());
    ApplyTx(l, b0, owned, 10);
    ApplyTx(l, b1, owned, 10);
    BOOST_REQUIRE_EQUAL(l.Validators().size(), 2U);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->end, 10 + 8640);
    BOOST_CHECK_EQUAL(l.GetValidator(other.id)->end, 10 + 105120);
    BOOST_CHECK_EQUAL(Ledger::BondWeight(*l.GetValidator(v.id)), 1500);     // 30 days: x1.5
    BOOST_CHECK_EQUAL(Ledger::BondWeight(*l.GetValidator(other.id)), 4000); // 1 year: x4

    // It renews by itself, keeps sealing over its end, and cannot be spent without an order.
    ApplyTx(l, order(v, BondOrder::STOP_RENEWING), owned, 10 + 8640 - RELEASE_BLOCKS + 1); // less than 7 days before the end
    BOOST_CHECK(l.GetValidator(v.id)->renew);
    EndBlock(l, 10 + 8640);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->end, 10 + 2 * 8640);
    // A validator has to be a miner: a coinbase of the last 7 days pays its owner.
    BOOST_CHECK(l.Prepare(8652).empty());
    CBlock mined;
    CMutableTransaction coinbase;
    coinbase.vout = owned;
    mined.vtx.push_back(MakeTransactionRef(coinbase));
    BeginBlock(l, mined, 8653, [](int) { return uint256{}; }, 0, MINED);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->mined, 8653);
    BOOST_CHECK_EQUAL(l.Prepare(8664).size(), 2U);
    BOOST_CHECK(l.Prepare(8653 + MINING_BLOCKS + 7).empty());
    BOOST_CHECK(!l.MaySpend(out0, 1'000'000));
    BOOST_CHECK_EQUAL(l.Release(out0, 1'000'000), 0);

    // Only the owner gives orders. Without renewing, the lock just ends, and redeeming then is free.
    ApplyTx(l, order(v, BondOrder::REDEEM), {}, 9000);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->exit, 0);
    ApplyTx(l, order(v, BondOrder::STOP_RENEWING), owned, 9000); // in time
    EndBlock(l, 10 + 2 * 8640);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->end, 10 + 2 * 8640);
    Ledger late = l;
    ApplyTx(late, order(v, BondOrder::REDEEM), owned, 10 + 2 * 8640);
    BOOST_CHECK_EQUAL(late.GetValidator(v.id)->penalty, 0);
    BOOST_CHECK_EQUAL(ApplyTx(late, spend(b0), {}, 10 + 2 * 8640 + RELEASE_BLOCKS), 0);
    BOOST_CHECK(late.GetValidator(v.id)->released);
    BOOST_CHECK_EQUAL(late.Pot(), 0);

    // Before the end it costs 5%, takes 7 days, and cannot be taken back or paid twice.
    ApplyTx(l, order(v, BondOrder::REDEEM), owned, 9012);
    ApplyTx(l, order(v, BondOrder::REDEEM), owned, 9013);
    ApplyTx(l, order(v, BondOrder::RENEW), owned, 9013);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->exit, 9012);
    BOOST_CHECK(!l.GetValidator(v.id)->renew);
    BOOST_CHECK_EQUAL(l.Prepare(9012).size(), 1U); // it signs no more
    BOOST_CHECK(!l.MaySpend(out0, 9012 + RELEASE_BLOCKS - 1));
    BOOST_CHECK(l.MaySpend(out0, 9012 + RELEASE_BLOCKS));
    BOOST_CHECK_EQUAL(l.RewardOf(out0), -500 * COIN);
    BOOST_CHECK_EQUAL(l.Pot(), 0);
    DataStream copy;
    copy << l;
    Ledger read;
    copy >> read;
    BOOST_CHECK_EQUAL(ApplyTx(read, spend(b0), {}, 9012 + RELEASE_BLOCKS), -500 * COIN);
    BOOST_CHECK_EQUAL(read.Pot(), 500 * COIN);

    // The next final checkpoint pays the 500 GEM to those who signed it; one that is not final keeps them.
    read.SetStartTickets(1);
    const int h = 9012 + RELEASE_BLOCKS + 12;
    BOOST_REQUIRE(read.AddTicket(Num(1), OWNER, 100 * TICKET_PRICE, Lock::DAYS_7, h - 300, h - 300 + LOCK_BLOCKS[0], other.id));
    read.Mined({owner}, h - 5);
    read.Prepare(h);
    BOOST_CHECK(!read.Finalize(h, BLOCK_A, REWARD, MINED));
    BOOST_CHECK_EQUAL(read.Pot(), 500 * COIN);
    read.Prepare(h + 12);
    BOOST_CHECK(read.AddSeal(h + 12, BLOCK_A, other.pub, Seal(other, h + 12, BLOCK_A)) == Ledger::SealResult::ACCEPTED);
    BOOST_CHECK(read.Finalize(h + 12, BLOCK_A, REWARD, MINED / 1000));
    BOOST_CHECK_EQUAL(read.Pot(), 0);
    const CAmount paid = read.GetValidator(other.id)->earned + read.TicketReward(Num(1));
    BOOST_CHECK(paid <= REWARD + 500 * COIN && paid >= REWARD + 500 * COIN - 2);
}

BOOST_AUTO_TEST_CASE(vaults_own_stake)
{
    const Key v = MakeKey(5);
    const uint256 hash = Num(0x55);
    const Owner vault{hash, true}, daily{hash};
    auto paid = [&](const Owner& o) { return std::vector<CTxOut>{{COIN, CScript() << (o.vault ? OP_5 : OP_2) << std::vector<unsigned char>(hash.begin(), hash.end())}}; };
    BOOST_CHECK(LockOutput(9, vault) != LockOutput(9, daily));
    BOOST_CHECK(LockOutput(9, vault) != LockOutput(10, vault));
    BOOST_CHECK(LockOutput(9, vault)[0] == OP_6 && LockOutput(9, daily)[0] == OP_3);
    BOOST_CHECK(!(vault == daily));

    // The kind of the owner is in the record, and the validator's key signs it with the rest.
    auto bond = [&](const Owner& owner, const Owner& payee, const Owner& locked, const Owner& signed_for, const Owner& signed_payee) {
        CMutableTransaction t;
        t.vin.emplace_back(COutPoint{Txid::FromUint256(v.id), 0});
        t.vout.emplace_back(MIN_BOND, LockOutput(0, locked));
        t.vout.emplace_back(0, RecordOutput(OpenBondRecord(0, 500, 2, true, owner, payee, v.pub, Sign(v, OpenBondMessage(signed_for, signed_payee, 500, 2, true)))));
        return CTransaction{t};
    };
    const CTransaction good{bond(vault, vault, vault, vault, vault)};
    auto fresh = [] { Ledger l; l.SetOpenBondHeight(0); l.SetVaultHeight(10); l.SetStartTickets(0); return l; };
    auto made = [&](const CTransaction& t, const Owner& payer, int height = 10) { Ledger l{fresh()}; ApplyTx(l, t, paid(payer), height); return l.Validators().size() == 1; };
    BOOST_CHECK(made(good, vault));
    BOOST_CHECK(!made(good, vault, 9));  // before vaults
    BOOST_CHECK(!made(good, daily));     // the key of a gem1z address with the same hash gives nothing
    BOOST_CHECK(!made(bond(vault, vault, daily, vault, vault), vault));
    BOOST_CHECK(!made(bond(daily, vault, vault, daily, vault), daily));
    BOOST_CHECK(!made(bond(vault, vault, vault, daily, vault), vault));
    BOOST_CHECK(!made(bond(vault, daily, vault, vault, vault), vault));
    BOOST_CHECK(made(bond(vault, daily, vault, vault, daily), vault));
    BOOST_CHECK(made(bond(daily, vault, daily, daily, vault), daily));
    BOOST_CHECK(!made(bond(daily, vault, daily, daily, vault), daily, 9));
    BOOST_CHECK(made(bond(daily, daily, daily, daily, daily), daily, 9));

    Ledger l{fresh()};
    ApplyTx(l, good, paid(vault), 10);
    BOOST_CHECK(l.GetValidator(v.id)->owner == vault && l.GetValidator(v.id)->payee == vault);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->period, 2);
    BOOST_CHECK_EQUAL(Ledger::BondWeight(*l.GetValidator(v.id)), 4000);
    // Mining counts when it pays the vault, not a gem1z address with the same hash.
    auto mine = [&](const Owner& o, int height) { CBlock b; CMutableTransaction c; c.vout = paid(o); b.vtx.push_back(MakeTransactionRef(c)); BeginBlock(l, b, height, [](int) { return BLOCK_A; }, 0, MINED); };
    mine(daily, 11);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->mined, 0);
    mine(vault, 12 * 25);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->mined, 300);

    // Tickets.
    auto ticket = [&](const Owner& owner, const Owner& locked, uint32_t n) { CMutableTransaction t; t.vin.emplace_back(COutPoint{Txid::FromUint256(v.id), 5 + n}); t.vout.emplace_back(5 * TICKET_PRICE, LockOutput(20 + LOCK_BLOCKS[3], locked)); t.vout.emplace_back(0, RecordOutput(TicketRecord(0, Lock::MONTHS_6, v.id, 20 + LOCK_BLOCKS[3], owner))); return CTransaction{t}; };
    const CTransaction t0{ticket(vault, vault, 0)};
    const Id tid{OutputId(COutPoint{t0.GetHash(), 0})};
    Ledger early{fresh()};
    ApplyTx(early, t0, {}, 9);
    BOOST_CHECK(early.Tickets().empty());
    ApplyTx(l, ticket(vault, daily, 1), {}, 20);
    ApplyTx(l, ticket(daily, vault, 2), {}, 20);
    BOOST_CHECK(l.Tickets().empty());
    ApplyTx(l, t0, {}, 20);
    BOOST_REQUIRE(l.GetTicket(tid));
    BOOST_CHECK(l.GetTicket(tid)->owner == vault && l.GetTicket(tid)->lock == Lock::MONTHS_6);
    // Only the vault moves it.
    CMutableTransaction move;
    move.vout.emplace_back(0, RecordOutput(DelegateRecord(COutPoint{t0.GetHash(), 0}, Id{})));
    ApplyTx(l, CTransaction{move}, paid(daily), 21);
    BOOST_CHECK(l.GetTicket(tid)->validator == v.id);

    // The saved ledger keeps the kinds. Without a vault it is written as before: the byte of the lock time only.
    DataStream copy;
    copy << l;
    Ledger read;
    copy >> read;
    BOOST_CHECK(read.GetValidator(v.id)->owner == vault && read.GetValidator(v.id)->payee == vault && read.GetValidator(v.id)->period == 2);
    BOOST_CHECK(read.GetTicket(tid)->owner == vault && read.GetTicket(tid)->lock == Lock::MONTHS_6);
    DataStream again, first;
    again << read;
    first << l;
    BOOST_CHECK(again.str() == first.str());
    Ticket plain;
    plain.owner = daily;
    plain.lock = Lock::MONTHS_3;
    DataStream one, two;
    one << plain;
    plain.owner = vault;
    two << plain;
    BOOST_CHECK_EQUAL(one.size(), two.size());
    BOOST_CHECK_EQUAL(static_cast<int>(one.str()[72]), 2);
    BOOST_CHECK_EQUAL(static_cast<unsigned char>(two.str()[72]), 0x82);

    // The reward of every day goes to the vault, and only the vault redeems.
    l.Prepare(300);
    BOOST_CHECK(l.AddSeal(300, BLOCK_A, v.pub, Seal(v, 300, BLOCK_A)) == Ledger::SealResult::ACCEPTED);
    BOOST_REQUIRE(l.Finalize(300, BLOCK_A, REWARD, COIN));
    for (int day = 2; day < 9; ++day) l.PayOut(day * PAYOUT_BLOCKS);
    const auto payouts{l.Payouts(9 * PAYOUT_BLOCKS)};
    BOOST_REQUIRE_EQUAL(payouts.size(), 1U);
    BOOST_CHECK(payouts[0].first == vault);
    std::vector<gemevm::Withdrawal> out;
    gemevm::AddPayouts(out, payouts);
    BOOST_CHECK(gemevm::BuildSettlement(9 * PAYOUT_BLOCKS, out)->vout[0].scriptPubKey == paid(vault)[0].scriptPubKey);
    CMutableTransaction redeem;
    redeem.vout.emplace_back(0, RecordOutput(BondOrderRecord(v.id, BondOrder::REDEEM)));
    ApplyTx(l, CTransaction{redeem}, paid(daily), 3000);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->exit, 0);
    ApplyTx(l, CTransaction{redeem}, paid(vault), 3000);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->exit, 3000);
    const Id bond_output{OutputId(COutPoint{good.GetHash(), 0})};
    BOOST_CHECK(!l.MaySpend(bond_output, 3000 + RELEASE_BLOCKS - 1) && l.MaySpend(bond_output, 3000 + RELEASE_BLOCKS));
}

BOOST_AUTO_TEST_CASE(a_bond_can_grow)
{
    const Key v = MakeKey(5), other = MakeKey(6), owner_key = MakeKey(7);
    const uint256 owner = KeyHash(owner_key.pub);
    const std::vector<CTxOut> owned{{COIN, CScript() << OP_2 << std::vector<unsigned char>(owner.begin(), owner.end())}};
    auto bond = [&](const Key& k) { CMutableTransaction t; t.vin.emplace_back(COutPoint{Txid::FromUint256(k.id), 0}); t.vout.emplace_back(MIN_BOND, LockOutput(0, owner)); t.vout.emplace_back(0, RecordOutput(OpenBondRecord(0, 500, 1, false, owner, owner, k.pub, Sign(k, OpenBondMessage(owner, owner, 500, 1, false))))); return CTransaction{t}; };
    const CTransaction b0 = bond(v), b1 = bond(other);
    const COutPoint o0{b0.GetHash(), 0}, o1{b1.GetHash(), 0};
    auto grow = [&](const COutPoint& from, CAmount to, const Id& id, const CScript& lock) { CMutableTransaction t; t.vin.emplace_back(from); t.vout.emplace_back(to, lock); t.vout.emplace_back(0, RecordOutput(BondAddRecord(0, id))); return t; };
    const CScript lock = LockOutput(0, owner);
    Ledger l;
    l.SetOpenBondHeight(0);
    ApplyTx(l, b0, owned, 10);
    ApplyTx(l, b1, owned, 10);
    l.Mined({owner}, 5000);
    l.Prepare(5004);
    const Ledger before = l;

    // Only the bond itself, with enough more, into an output of the same owner, once.
    BOOST_CHECK(!MaySpend(l, CTransaction{grow(o0, MIN_BOND + TICKET_PRICE - 1, v.id, lock)}, 5010));
    BOOST_CHECK(!MaySpend(l, CTransaction{grow(o0, MIN_BOND + TICKET_PRICE, v.id, LockOutput(0, OWNER))}, 5010));
    BOOST_CHECK(!MaySpend(l, CTransaction{grow(o0, MIN_BOND + TICKET_PRICE, other.id, lock)}, 5010));
    BOOST_CHECK(!MaySpend(l, CTransaction{grow(o0, MIN_BOND + TICKET_PRICE, Num(9), lock)}, 5010));
    CMutableTransaction two = grow(o0, 2 * MIN_BOND, v.id, lock); // two bonds into one output
    two.vin.emplace_back(o1);
    BOOST_CHECK(!MaySpend(l, CTransaction{two}, 5010));
    two.vout.emplace_back(0, RecordOutput(BondAddRecord(0, other.id)));
    BOOST_CHECK(!MaySpend(l, CTransaction{two}, 5010));

    // It grows, is locked again for 6 months, releases no reward, and the new part counts after a day.
    CMutableTransaction more = grow(o0, MIN_BOND + 50 * TICKET_PRICE, v.id, lock);
    // A record before it that wants the same output for a new validator gets nothing.
    const Key thief = MakeKey(8);
    more.vout.insert(more.vout.begin() + 1, CTxOut{0, RecordOutput(OpenBondRecord(0, 500, 1, false, owner, owner, thief.pub, Sign(thief, OpenBondMessage(owner, owner, 500, 1, false))))});
    const CTransaction add{more};
    BOOST_CHECK(MaySpend(l, add, 5010));
    BOOST_CHECK_EQUAL(RewardOf(l, add), 0);
    BOOST_CHECK_EQUAL(ApplyTx(l, add, owned, 5010), 0);
    BOOST_CHECK(!l.GetValidator(thief.id));
    const Id out = OutputId(COutPoint{add.GetHash(), 0});
    BOOST_CHECK(l.GetValidator(v.id)->bond_output == out);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->bond, MIN_BOND + 50 * TICKET_PRICE);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->end, 5010 + 51840);
    BOOST_CHECK_EQUAL(l.GetValidator(v.id)->height, 10); // it goes on signing
    BOOST_CHECK(!l.MaySpend(out, 1'000'000));
    BOOST_CHECK(l.MaySpend(OutputId(o0), 5011)); // the old output is no bond any more
    BOOST_CHECK_EQUAL(l.Prepare(5292).size(), 2U);
    BOOST_CHECK_EQUAL(Ledger::BondWeight(*l.GetValidator(v.id)), 3000);
    DataStream copy;
    copy << l;
    Ledger read;
    copy >> read;
    read.Prepare(5304);
    BOOST_CHECK_EQUAL(Ledger::BondWeight(*read.GetValidator(v.id)), 4500);

    // Redeemed before the new end: 5% of all of it.
    BOOST_CHECK(read.Redeem(v.id, 5400));
    BOOST_CHECK_EQUAL(read.GetValidator(v.id)->penalty, 750 * COIN);
    BOOST_CHECK_EQUAL(read.Release(out, 5400 + RELEASE_BLOCKS), -750 * COIN);

    // A payment that waited while the bond was redeemed stays valid, and frees nothing.
    Ledger late = before;
    BOOST_CHECK(late.Redeem(v.id, 5005));
    const CAmount penalty = late.GetValidator(v.id)->penalty;
    const int end = late.GetValidator(v.id)->end;
    for (const int h : {5010, 5005 + RELEASE_BLOCKS + 1}) {
        Ledger x = late;
        BOOST_CHECK(MaySpend(x, add, h));
        BOOST_CHECK_EQUAL(RewardOf(x, add), 0);
        BOOST_CHECK_EQUAL(ApplyTx(x, add, owned, h), 0);
        BOOST_CHECK(!x.GetValidator(v.id)->released);
        BOOST_CHECK_EQUAL(x.GetValidator(v.id)->exit, 5005);
        BOOST_CHECK_EQUAL(x.GetValidator(v.id)->end, end);
        BOOST_CHECK_EQUAL(x.GetValidator(v.id)->penalty, penalty);
        BOOST_CHECK_EQUAL(x.MaySpend(out, 5005 + RELEASE_BLOCKS - 1), false);
    }
}

BOOST_AUTO_TEST_CASE(rewards_are_paid_every_day)
{
    const Key v = MakeKey(5);
    const uint256 owner{uint256{9}}, payee{uint256{8}};
    Ledger l;
    l.SetStartTickets(0);
    l.SetOpenBondHeight(0);
    BOOST_REQUIRE(l.AddOpenValidator(v.id, owner, payee, uint256{1}, MIN_BOND, 500, 1, 0, true));
    CAmount got{0}, first{0}, all{0};
    int first_height{0};
    // Twelve days in which it mines and signs every checkpoint. It never gets more than it earned, and always a week later.
    std::vector<CAmount> earned_at(12 * PAYOUT_BLOCKS + 1);
    for (int h = 2; h <= 12 * PAYOUT_BLOCKS; ++h) {
        const auto payouts{l.Payouts(h)};
        BOOST_CHECK(payouts.empty() || h % PAYOUT_BLOCKS == 0);
        l.PayOut(h);
        for (const auto& [to, value] : payouts) {
            BOOST_CHECK(to == payee); // not to the owner of the bond
            got += value;
            if (!first) { first = value; first_height = h; }
        }
        BOOST_CHECK_EQUAL(l.GetValidator(v.id)->paid, got);
        l.Mined({owner}, h);
        if (h % CHECKPOINT_INTERVAL == 0) {
            if (l.PreparedHeight() == h - CHECKPOINT_INTERVAL && !l.Active().empty()) {
                BOOST_CHECK(l.AddSeal(h - CHECKPOINT_INTERVAL, BLOCK_A, v.pub, Seal(v, h - CHECKPOINT_INTERVAL, BLOCK_A)) == Ledger::SealResult::ACCEPTED);
                if (l.Finalize(h - CHECKPOINT_INTERVAL, BLOCK_A, REWARD, 0)) all += REWARD;
            }
            l.Prepare(h);
        }
        earned_at[h] = all;
        BOOST_CHECK_EQUAL(l.GetValidator(v.id)->earned + got, all);
        if (h > RELEASE_BLOCKS) BOOST_CHECK(got <= earned_at[h - RELEASE_BLOCKS]);
    }
    BOOST_CHECK(first > 0);
    BOOST_CHECK_EQUAL(first_height, 9 * PAYOUT_BLOCKS); // the first day has no reward yet, the second is held for 7 more
    // Saved and read again it pays the same.
    DataStream s;
    s << l;
    Ledger copy;
    s >> copy;
    BOOST_CHECK(copy.Payouts(13 * PAYOUT_BLOCKS) == l.Payouts(13 * PAYOUT_BLOCKS));
    BOOST_CHECK_EQUAL(l.Payouts(13 * PAYOUT_BLOCKS).size(), 1U);
    BOOST_CHECK(l.Payouts(13 * PAYOUT_BLOCKS + 1).empty());

    // Signing twice loses what is not paid yet; redeeming pays the rest with the bond.
    Ledger twice = l;
    const int at{l.PreparedHeight()};
    BOOST_CHECK(twice.ProveDoubleSeal(at, v.pub, BLOCK_A, Seal(v, at, BLOCK_A), BLOCK_B, Seal(v, at, BLOCK_B), at + 1));
    BOOST_CHECK(twice.Payouts(13 * PAYOUT_BLOCKS).empty());
    BOOST_CHECK(twice.Unminted() >= all - got);
    const int asked{13 * PAYOUT_BLOCKS - 1};
    BOOST_REQUIRE(l.Redeem(v.id, asked));
    CAmount later{0};
    for (int h = asked + 1; h < asked + RELEASE_BLOCKS; ++h) {
        for (const auto& [to, value] : l.Payouts(h)) later += value;
        l.PayOut(h);
    }
    const CAmount rest{l.Release(uint256{1}, asked + RELEASE_BLOCKS)};
    BOOST_CHECK_EQUAL(got + later + rest, all - 500 * COIN);
    BOOST_CHECK(l.Payouts(30 * PAYOUT_BLOCKS).empty());
}

BOOST_AUTO_TEST_CASE(validator_names)
{
    for (const char* good : {"", "A", "Emerald Node", "node-7", "abcdefghijklmnopqrstuvwx"}) BOOST_CHECK(IsValidName(good));
    for (const char* bad : {" A", "A ", "-A", "A-", "A  B", "A -B", "A_B", "abcdefghijklmnopqrstuvwxy", "N\xc3\xb6" "de", "<b>", "A\nB"}) BOOST_CHECK(!IsValidName(bad));

    const Key a = MakeKey(5), b = MakeKey(6), owner_key = MakeKey(7);
    const uint256 owner = KeyHash(owner_key.pub);
    const int end = 1 + MIN_BOND_LOCK + 10;
    auto bond = [&](const Key& v) { CMutableTransaction t; t.vout.emplace_back(MIN_BOND, LockOutput(end, owner)); t.vout.emplace_back(0, RecordOutput(BondRecord(0, 500, end, owner, v.pub, Sign(v, BondMessage(owner, 500, end))))); return t; };
    auto named = [&](const Key& signer, const Key& v, uint32_t count, std::string_view name) { CMutableTransaction t; t.vout.emplace_back(0, RecordOutput(NameRecord(count, name, v.pub, Sign(signer, NameMessage(count, name))))); return CTransaction{t}; };
    Ledger l;
    l.SetOpenBondHeight(1'000'000);
    // The name may come with the bond, in one transaction.
    CMutableTransaction first = bond(a);
    first.vout.emplace_back(0, RecordOutput(NameRecord(1, "Emerald Node", a.pub, Sign(a, NameMessage(1, "Emerald Node")))));
    ApplyTx(l, CTransaction{first}, {}, 1);
    BOOST_CHECK_EQUAL(l.NameOf(a.id), "Emerald Node");
    ApplyTx(l, named(b, b, 1, "Blue"), {}, 1); // not a validator yet
    BOOST_CHECK_EQUAL(l.NameOf(b.id), "");
    ApplyTx(l, CTransaction{bond(b)}, {}, 1);

    // The names are not in the hash of the ledger, which blocks commit to.
    DataStream before, after;
    before << l;
    ApplyTx(l, named(b, b, 1, "emerald-NODE"), {}, 2); // taken, also when written another way
    BOOST_CHECK_EQUAL(l.NameOf(b.id), "");
    BOOST_CHECK(l.NameTaken(b.id, "EmeraldNode") && !l.NameTaken(a.id, "EmeraldNode"));
    ApplyTx(l, named(b, a, 2, "Stolen"), {}, 2); // signed by somebody else
    BOOST_CHECK_EQUAL(l.NameOf(a.id), "Emerald Node");
    ApplyTx(l, named(a, a, 2, "Ruby"), {}, 3);
    BOOST_CHECK_EQUAL(l.NameOf(a.id), "Ruby");
    ApplyTx(l, named(a, a, 1, "Emerald Node"), {}, 4); // the old record again
    BOOST_CHECK_EQUAL(l.NameOf(a.id), "Ruby");
    ApplyTx(l, named(b, b, 1, "Emerald Node"), {}, 5); // free now
    BOOST_CHECK_EQUAL(l.NameOf(b.id), "Emerald Node");
    ApplyTx(l, named(a, a, 3, ""), {}, 6);
    BOOST_CHECK_EQUAL(l.NameOf(a.id), "");
    after << l;
    BOOST_CHECK(before.str() == after.str());
}

// SealsIn reads the validly-signed seals out of a block body, for any checkpoint height, and this is what
// the Option C recovery test (CompetingFinalProven) counts. It must keep only the seals whose post-quantum
// signature verifies, report each one's checkpoint height, and ignore everything else in the block.
BOOST_AUTO_TEST_CASE(seals_in_block_keep_only_valid)
{
    const Key a = MakeKey(1), b = MakeKey(2), c = MakeKey(3);

    auto seal_out = [](int h, const uint256& hash, const Key& k, const std::vector<unsigned char>& sig) {
        return CTxOut{0, RecordOutput(SealRecord(h, hash, k.pub, sig))};
    };

    CMutableTransaction coinbase; // the seals a block can carry, valid and not
    coinbase.vin.emplace_back();
    coinbase.vout = {
        seal_out(H, BLOCK_A, a, Seal(a, H, BLOCK_A)),            // valid, checkpoint H, block A
        seal_out(H, BLOCK_B, b, Seal(b, H, BLOCK_B)),            // valid, checkpoint H, block B (a conflict)
        seal_out(H + CHECKPOINT_INTERVAL, BLOCK_A, c, Seal(c, H + CHECKPOINT_INTERVAL, BLOCK_A)), // valid, later checkpoint
        seal_out(H, BLOCK_A, c, Seal(c, H, BLOCK_B)),            // signature is over a different block: rejected
        {0, CScript() << OP_RETURN << std::vector<unsigned char>{'x'}}, // not a seal at all: ignored
    };
    CMutableTransaction other; // a second transaction's seal is found too
    other.vin.emplace_back();
    other.vout = {seal_out(H, BLOCK_A, c, Seal(c, H, BLOCK_A))}; // valid, checkpoint H, block A

    CBlock block;
    block.vtx = {MakeTransactionRef(coinbase), MakeTransactionRef(other)};

    const std::vector<SealInfo> seals = SealsIn(block);
    BOOST_CHECK_EQUAL(seals.size(), 4U); // the four valid ones; the bad signature and the OP_RETURN are gone

    // Count, per checkpoint height, the validly-sealed blocks -- exactly what the recovery test sums.
    auto found = [&](int h, const uint256& hash, const Key& k) {
        return std::any_of(seals.begin(), seals.end(), [&](const SealInfo& s) {
            return s.height == h && s.block_hash == hash &&
                   std::equal(s.validator_key.begin(), s.validator_key.end(), k.pub.begin(), k.pub.end());
        });
    };
    BOOST_CHECK(found(H, BLOCK_A, a));
    BOOST_CHECK(found(H, BLOCK_B, b));                       // the conflict is visible
    BOOST_CHECK(found(H, BLOCK_A, c));
    BOOST_CHECK(found(H + CHECKPOINT_INTERVAL, BLOCK_A, c)); // and its own height is reported
    BOOST_CHECK(!found(H, BLOCK_B, c));                      // the forged seal never appears

    // At checkpoint H the branch shows A sealed by {a, c} and B sealed by {b}: the recovery count keys on
    // height, so a seal for H + CHECKPOINT_INTERVAL is not mixed in.
    int at_H = 0;
    for (const SealInfo& s : seals) at_H += (s.height == H);
    BOOST_CHECK_EQUAL(at_H, 3);
}

BOOST_AUTO_TEST_SUITE_END()

namespace {
struct FinalityChainSetup : public TestChain100Setup {
    FinalityChainSetup() : TestChain100Setup{ChainType::REGTEST, {.extra_args = {"-finalityheight=101", "-finalitystarttickets=1"}}} {}
};
} // namespace

BOOST_FIXTURE_TEST_SUITE(finality_node_tests, FinalityChainSetup)

BOOST_AUTO_TEST_CASE(nobody_can_invent_a_payout)
{
    // A settlement with a payment that the ledger does not owe makes the block invalid.
    mineBlocks(5);
    LOCK(::cs_main);
    Chainstate& chain{m_node.chainman->ActiveChainstate()};
    const CScript to{CScript() << OP_2 << std::vector<unsigned char>(32, 7)};
    CBlock good{CreateBlock({}, to)};
    BOOST_CHECK(TestBlockValidity(chain, good, /*check_pow=*/false, /*check_merkle_root=*/true).IsValid());
    std::vector<gemevm::Withdrawal> invented;
    gemevm::AddPayouts(invented, {{uint256{9}, 5 * COIN}});
    CBlock bad{good};
    bad.vtx.insert(bad.vtx.begin() + 1, gemevm::BuildSettlement(chain.m_chain.Height() + 1, invented));
    node::RegenerateCommitments(bad, *m_node.chainman);
    const BlockValidationState state{TestBlockValidity(chain, bad, /*check_pow=*/false, /*check_merkle_root=*/true)};
    BOOST_CHECK_EQUAL(state.GetRejectReason(), "bad-settlement");
}

BOOST_AUTO_TEST_CASE(node_seals_and_keeps_final_blocks)
{
    const auto& consensus = m_node.chainman->GetConsensus();
    BOOST_CHECK_EQUAL(GetMinerSubsidy(100, consensus), GetBlockSubsidy(100, consensus));
    BOOST_CHECK_EQUAL(GetMinerSubsidy(101, consensus), GetBlockSubsidy(101, consensus) - GetBlockSubsidy(101, consensus) / 10);

    const CScript coinbase_script = CScript() << ToByteVector(coinbaseKey.GetPubKey()) << OP_CHECKSIG;
    mineBlocks(150); // coinbases 1..150 can be spent at 250

    // One transaction: a bond of 10,000 GEM, a ticket of 100 GEM, and change.
    const Key v = MakeKey(5), owner_key = MakeKey(6);
    const uint256 owner = KeyHash(owner_key.pub);
    const int height = 252, ticket_end = height + LOCK_BLOCKS[0] + 50;
    std::vector<CTransactionRef> funds(m_coinbase_txns.begin(), m_coinbase_txns.begin() + 150);
    std::vector<COutPoint> inputs;
    CAmount in = 0;
    for (const auto& c : funds) {
        inputs.emplace_back(c->GetHash(), 0);
        in += c->vout[0].nValue;
    }
    // The GEM go to the owner first, who has to sign for the bond.
    const CScript owner_script{CScript() << OP_2 << std::vector<unsigned char>(owner.begin(), owner.end())};
    const auto fund = CreateValidMempoolTransaction(funds, inputs, 1, {coinbaseKey}, {{in - COIN, owner_script}}, /*submit=*/false);
    std::vector<CTxOut> outs{
        {MIN_BOND, LockOutput(0, owner)},
        {TICKET_PRICE, LockOutput(ticket_end, owner)},
        {0, RecordOutput(OpenBondRecord(0, 500, 0, true, owner, owner, v.pub, Sign(v, OpenBondMessage(owner, owner, 500, 0, true))))},
        {0, RecordOutput(TicketRecord(1, Lock::DAYS_7, v.id, ticket_end, owner))},
        {in - MIN_BOND - TICKET_PRICE - 2 * COIN, coinbase_script},
    };
    CMutableTransaction stake;
    stake.vin.emplace_back(COutPoint{fund.GetHash(), 0});
    stake.vout = outs;
    {
        PrecomputedTransactionData txdata;
        txdata.Init(stake, {fund.vout[0]}, /*force=*/true);
        ScriptExecutionData execdata;
        execdata.m_annex_init = true;
        execdata.m_annex_present = false;
        uint256 sighash;
        BOOST_REQUIRE(SignatureHashSchnorr(sighash, execdata, stake, 0, SIGHASH_DEFAULT, SigVersion::WITNESS_V2_MLDSA, txdata, MissingDataBehavior::FAIL));
        stake.vin[0].scriptWitness = CScriptWitness{std::vector<std::vector<unsigned char>>{Sign(owner_key, {sighash.begin(), sighash.end()}), {owner_key.pub.begin(), owner_key.pub.end()}}};
    }
    {
        // Spending a bond that is not in a block yet: every block with both would be invalid.
        CreateAndProcessBlock({fund}, coinbase_script);
        const MempoolAcceptResult sent = WITH_LOCK(::cs_main, return m_node.chainman->ProcessTransaction(MakeTransactionRef(stake)));
        BOOST_REQUIRE_MESSAGE(sent.m_result_type == MempoolAcceptResult::ResultType::VALID, sent.m_state.ToString());
        CMutableTransaction early;
        early.vin.emplace_back(COutPoint{stake.GetHash(), 0});
        early.vout.emplace_back(MIN_BOND - COIN, coinbase_script);
        const MempoolAcceptResult no = WITH_LOCK(::cs_main, return m_node.chainman->ProcessTransaction(MakeTransactionRef(early)));
        BOOST_CHECK_EQUAL(no.m_state.GetRejectReason(), "bad-txns-stake-unconfirmed");
    }
    CreateAndProcessBlock({stake}, coinbase_script);
    BOOST_CHECK_EQUAL(WITH_LOCK(::cs_main, return m_node.chainman->ActiveChain().Height()), height);

    // After the waiting day the validator seals checkpoint 540 in the next block.
    CreateAndProcessBlock({}, CScript() << OP_2 << std::vector<unsigned char>(owner.begin(), owner.end())); // it is a miner
    mineBlocks(540 - height - 1);

    // The bond stays locked although its script alone would let the owner spend it.
    {
        CBlock theft = CreateBlock({}, coinbase_script);
        CMutableTransaction steal;
        steal.vin.emplace_back(COutPoint{stake.GetHash(), 0});
        steal.vout.emplace_back(MIN_BOND - COIN, coinbase_script);
        LOCK(::cs_main);
        BOOST_CHECK(!BondsMayBeSpentAtTip(CTransaction{steal}));
        BOOST_CHECK(BondsMayBeSpentAtTip(*theft.vtx[0]));
    }
    uint256 checkpoint;
    {
        LOCK(::cs_main);
        checkpoint = m_node.chainman->ActiveChain()[540]->GetBlockHash();
        const auto ledger = FinalityLedgerAtTip();
        BOOST_REQUIRE(ledger);
        BOOST_CHECK_EQUAL(ledger->PreparedHeight(), 540);
        BOOST_CHECK_EQUAL(ledger->Active().size(), 1U);
        BOOST_CHECK(ledger->Started(GetMinedSupply(540, Params().GetConsensus())));
    }
    const CTransactionRef change = MakeTransactionRef(stake);
    const auto seal = CreateValidMempoolTransaction(
        {change}, {COutPoint{change->GetHash(), 4}}, height, {coinbaseKey},
        {{0, RecordOutput(SealRecord(540, checkpoint, v.pub, Seal(v, 540, checkpoint)))}, {change->vout[4].nValue - COIN, coinbase_script}},
        /*submit=*/false);
    CreateAndProcessBlock({seal}, coinbase_script);
    mineBlocks(CHECKPOINT_INTERVAL - 1);
    {
        LOCK(::cs_main);
        BOOST_CHECK_EQUAL(m_node.chainman->ActiveChain().Height(), 552);
        const auto ledger = FinalityLedgerAtTip();
        BOOST_REQUIRE(ledger);
        BOOST_CHECK(ledger->FinalAt(540) == checkpoint);
        BOOST_CHECK(ledger->RewardOf(OutputId(COutPoint{stake.GetHash(), 1})) > 0);
    }

    // Option C (docs/FINALITY.md): a chain that leaves out the final block is no longer refused at header
    // time -- its header is accepted -- but the node never adopts it unless it proves a conflicting
    // finalization. A seal-less fork, however it is mined, does not move the active tip away from the
    // final block.
    CBlockHeader fork;
    {
        LOCK(::cs_main);
        const CBlockIndex* parent = m_node.chainman->ActiveChain()[538];
        fork.nVersion = 0x20000000;
        fork.hashPrevBlock = parent->GetBlockHash();
        fork.nTime = parent->GetMedianTimePast() + 100;
        fork.nBits = GetNextWorkRequired(parent, &fork, consensus);
    }
    while (!CheckHeaderProofOfWork(fork, consensus)) ++fork.nNonce;
    BlockValidationState state;
    BOOST_CHECK(m_node.chainman->ProcessNewBlockHeaders({{fork}}, /*min_pow_checked=*/true, state));
    {
        LOCK(::cs_main);
        BOOST_CHECK_EQUAL(m_node.chainman->ActiveChain().Height(), 552);
        BOOST_CHECK(m_node.chainman->ActiveChain()[540]->GetBlockHash() == checkpoint);
    }
}

BOOST_AUTO_TEST_SUITE_END()
