// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Vault addresses (gem2z...): witness v5, an ML-DSA-44 and an SLH-DSA-SHA2-128s signature, both needed.

#include <addresstype.h>
#include <bech32.h>
#include <bitgem/consensus/outputs.h>
#include <bitgem/crypto/mldsa.h>
#include <bitgem/crypto/slhdsa.h>
#include <bitgem/finality/chain.h>
#include <crypto/sha256.h>
#include <key_io.h>
#include <policy/policy.h>
#include <primitives/transaction.h>
#include <script/interpreter.h>
#include <script/script.h>
#include <script/script_error.h>
#include <script/solver.h>
#include <test/util/random.h>
#include <test/util/setup_common.h>
#include <util/chaintype.h>
#include <util/strencodings.h>

#include <boost/test/unit_test.hpp>

#include <array>
#include <vector>

BOOST_FIXTURE_TEST_SUITE(vault_tests, BasicTestingSetup)

namespace {
using Bytes = std::vector<unsigned char>;

struct Keys {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> mpub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> msec;
    std::array<unsigned char, slhdsa::PUBLIC_KEY_SIZE> spub;
    std::array<unsigned char, slhdsa::SECRET_KEY_SIZE> ssec;

    explicit Keys(unsigned char fill)
    {
        std::array<unsigned char, mldsa44::SEED_SIZE> mseed;
        std::array<unsigned char, slhdsa::SEED_SIZE> sseed;
        mseed.fill(fill);
        sseed.fill(fill);
        BOOST_REQUIRE(mldsa44::KeyPairFromSeed(mseed, mpub, msec));
        BOOST_REQUIRE(slhdsa::KeyPairFromSeed(sseed, spub, ssec));
    }
    Bytes Program() const
    {
        Bytes hash(CSHA256::OUTPUT_SIZE);
        CSHA256().Write(mpub.data(), mpub.size()).Write(spub.data(), spub.size()).Finalize(hash.data());
        return hash;
    }
    CScript Script() const { return CScript{} << OP_5 << Program(); }
};

struct Spend {
    CMutableTransaction tx;
    std::vector<CTxOut> spent;

    explicit Spend(const CScript& from)
    {
        tx.version = 2;
        tx.vin.emplace_back(COutPoint{Txid::FromUint256(uint256::ONE), 0});
        tx.vout.emplace_back(9 * COIN, from);
        spent.emplace_back(10 * COIN, from);
    }
    uint256 Hash(SigVersion version = SigVersion::WITNESS_V5_VAULT) const
    {
        PrecomputedTransactionData txdata;
        txdata.Init(tx, std::vector<CTxOut>{spent}, /*force=*/true);
        ScriptExecutionData execdata;
        execdata.m_annex_init = true;
        execdata.m_annex_present = false;
        uint256 hash;
        BOOST_REQUIRE(SignatureHashSchnorr(hash, execdata, tx, 0, SIGHASH_DEFAULT, version, txdata, MissingDataBehavior::FAIL));
        return hash;
    }
    ScriptError Check(const std::vector<Bytes>& witness, script_verify_flags flags = STANDARD_SCRIPT_VERIFY_FLAGS) const
    {
        CMutableTransaction signed_tx{tx};
        signed_tx.vin[0].scriptWitness = CScriptWitness{witness};
        const CTransaction final_tx{signed_tx};
        PrecomputedTransactionData txdata;
        txdata.Init(final_tx, std::vector<CTxOut>{spent});
        ScriptError err;
        const bool ok{VerifyScript({}, spent[0].scriptPubKey, &final_tx.vin[0].scriptWitness, flags,
                                   TransactionSignatureChecker{&final_tx, 0, spent[0].nValue, txdata, MissingDataBehavior::ASSERT_FAIL}, &err)}; // as nodes do: the hashes must have been made
        BOOST_CHECK_EQUAL(ok, err == SCRIPT_ERR_OK);
        return err;
    }
};

Bytes SignMldsa(const Keys& k, const uint256& hash)
{
    Bytes sig(mldsa44::SIGNATURE_SIZE);
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random{};
    BOOST_REQUIRE(mldsa44::Sign(std::span<unsigned char, mldsa44::SIGNATURE_SIZE>{sig}, hash, k.msec, random));
    return sig;
}

Bytes SignSlhdsa(const Keys& k, std::span<const unsigned char> hash, unsigned char rnd = 0)
{
    Bytes sig(slhdsa::SIGNATURE_SIZE);
    std::array<unsigned char, slhdsa::RANDOM_SIZE> random;
    random.fill(rnd);
    BOOST_REQUIRE(slhdsa::Sign(std::span<unsigned char, slhdsa::SIGNATURE_SIZE>{sig}, hash, k.ssec, random));
    return sig;
}

template <typename C> Bytes ToBytes(const C& c) { return {c.begin(), c.end()}; }
} // namespace

BOOST_AUTO_TEST_CASE(slhdsa_sign_and_verify)
{
    const Keys a{1}, a2{1}, b{2};
    BOOST_CHECK(a.spub == a2.spub && a.ssec == a2.ssec);
    BOOST_CHECK(a.spub != b.spub);
    const Bytes msg{m_rng.randbytes(32)};
    const Bytes sig{SignSlhdsa(a, msg)}, hedged{SignSlhdsa(a, msg, 0x55)};
    BOOST_CHECK(slhdsa::Verify(sig, msg, a.spub));
    BOOST_CHECK(slhdsa::Verify(hedged, msg, a.spub));
    BOOST_CHECK(sig != hedged);
    BOOST_CHECK(!slhdsa::Verify(sig, msg, b.spub));
    Bytes changed{msg};
    changed[31] ^= 1;
    BOOST_CHECK(!slhdsa::Verify(sig, changed, a.spub));
    // One changed bit in any part of the signature: randomizer, FORS, and every layer of the hypertree.
    for (size_t pos{0}; pos < sig.size(); pos += 97) {
        Bytes bad{sig};
        bad[pos] ^= 1 << (pos % 8);
        BOOST_CHECK(!slhdsa::Verify(bad, msg, a.spub));
    }
    BOOST_CHECK(!slhdsa::Verify(std::span{sig}.first(sig.size() - 1), msg, a.spub));
    BOOST_CHECK(!slhdsa::Verify({}, msg, a.spub));
    BOOST_CHECK(!slhdsa::Verify(sig, msg, std::span{a.spub}.first(31)));
}

BOOST_AUTO_TEST_CASE(vault_needs_both_signatures)
{
    const Keys k{7}, thief{8};
    const Spend s{k.Script()};
    const uint256 hash{s.Hash()};
    const Bytes m{SignMldsa(k, hash)}, h{SignSlhdsa(k, hash)}, mp{ToBytes(k.mpub)}, hp{ToBytes(k.spub)};
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp}), SCRIPT_ERR_OK);

    // ML-DSA is broken: the thief can make that signature, but not the other one.
    BOOST_CHECK_EQUAL(s.Check({m, mp, SignSlhdsa(thief, hash), hp}), SCRIPT_ERR_SLHDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({m, mp, Bytes(slhdsa::SIGNATURE_SIZE), hp}), SCRIPT_ERR_SLHDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({m, mp, {}, hp}), SCRIPT_ERR_SLHDSA_SIG_SIZE);
    BOOST_CHECK_EQUAL(s.Check({m, mp, SignSlhdsa(thief, hash), ToBytes(thief.spub)}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({m, mp}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    // SLH-DSA is broken: the other way round.
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(thief, hash), mp, h, hp}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({Bytes(mldsa44::SIGNATURE_SIZE), mp, h, hp}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({{}, mp, h, hp}), SCRIPT_ERR_MLDSA_SIG_SIZE);
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(thief, hash), ToBytes(thief.mpub), h, hp}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({h, hp}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    // Another order, something added, nothing at all, a hash type byte.
    BOOST_CHECK_EQUAL(s.Check({h, hp, m, mp}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp, {0x50}}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    Bytes typed{m};
    typed.push_back(SIGHASH_ALL);
    BOOST_CHECK_EQUAL(s.Check({typed, mp, h, hp}), SCRIPT_ERR_MLDSA_SIG_SIZE);

    // The signatures belong to this payment only.
    Spend other{s};
    other.tx.vout[0].nValue -= 1;
    BOOST_CHECK_EQUAL(other.Check({m, mp, h, hp}), SCRIPT_ERR_MLDSA_SIG);
    other = s;
    other.spent[0].nValue += 1;
    BOOST_CHECK_EQUAL(other.Check({m, mp, h, hp}), SCRIPT_ERR_MLDSA_SIG);
    // A signature for a gem1z spend is one for something else, even over the same transaction.
    const uint256 single{s.Hash(SigVersion::WITNESS_V2_MLDSA)};
    BOOST_CHECK(single != hash);
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(k, single), mp, SignSlhdsa(k, single), hp}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({m, mp, SignSlhdsa(k, single), hp}), SCRIPT_ERR_SLHDSA_SIG);
}

BOOST_AUTO_TEST_CASE(vault_lock)
{
    // A ticket or bond of a vault, witness v6: the same two signatures, and not before its height.
    const Keys k{7}, thief{8};
    Bytes vault{k.Program()};
    const gemfinal::Owner owner{uint256{vault}, true};
    const CScript locked{gemfinal::LockOutput(500, owner)}, last{gemfinal::LockScript(500, owner)};
    const Bytes end(last.begin(), last.end()), mp{ToBytes(k.mpub)}, hp{ToBytes(k.spub)};
    BOOST_CHECK_EQUAL(HexStr(end), "f4010000");
    Spend s{locked};
    s.tx.nLockTime = 500;
    s.tx.vin[0].nSequence = 0xfffffffd;
    const uint256 hash{s.Hash()};
    const Bytes m{SignMldsa(k, hash)}, h{SignSlhdsa(k, hash)};
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp, end}), SCRIPT_ERR_OK);
    BOOST_CHECK_EQUAL(s.Check({m, mp, SignSlhdsa(thief, hash), hp, end}), SCRIPT_ERR_SLHDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(thief, hash), mp, h, hp, end}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(thief, hash), ToBytes(thief.mpub), SignSlhdsa(thief, hash), ToBytes(thief.spub), end}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    // Another height, none, a longer one, or something added.
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp, {0, 0, 0, 0}}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp, {0xf4, 1, 0, 0, 0}}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({m, mp, h, hp, end, {}}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(s.Check({}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);

    // Too soon, or with a sequence that switches the lock time off, or a time instead of a height.
    auto with = [&](uint32_t lock_time, uint32_t sequence) {
        Spend x{s};
        x.tx.nLockTime = lock_time;
        x.tx.vin[0].nSequence = sequence;
        const uint256 other{x.Hash()};
        return x.Check({SignMldsa(k, other), mp, SignSlhdsa(k, other), hp, end});
    };
    BOOST_CHECK_EQUAL(with(499, 0xfffffffd), SCRIPT_ERR_UNSATISFIED_LOCKTIME);
    BOOST_CHECK_EQUAL(with(500, 0xffffffff), SCRIPT_ERR_UNSATISFIED_LOCKTIME);
    BOOST_CHECK_EQUAL(with(LOCKTIME_THRESHOLD + 500, 0xfffffffd), SCRIPT_ERR_UNSATISFIED_LOCKTIME);
    BOOST_CHECK_EQUAL(with(501, 0xfffffffd), SCRIPT_ERR_OK);

    // A signature for coins of the vault itself does not open its ticket.
    Spend open{s};
    open.spent[0].scriptPubKey = k.Script();
    const uint256 plain{open.Hash()};
    BOOST_CHECK_EQUAL(s.Check({SignMldsa(k, plain), mp, SignSlhdsa(k, plain), hp, end}), SCRIPT_ERR_MLDSA_SIG);

    std::vector<Bytes> solutions;
    BOOST_CHECK_EQUAL(GetTxnOutputType(Solver(locked, solutions)), "witness_v6_vault_lock");
    BOOST_CHECK(IsQuantumSafeOutput(locked));
    BOOST_CHECK(HasVaultOutput(CTransaction{s.tx}));
}

BOOST_AUTO_TEST_CASE(vault_flag)
{
    // Without its flag (blocks before the start height) the output is an unknown witness version, as for older nodes.
    const Keys k{9};
    const Spend s{k.Script()};
    const script_verify_flags before{SCRIPT_VERIFY_P2SH | SCRIPT_VERIFY_WITNESS | SCRIPT_VERIFY_TAPROOT | SCRIPT_VERIFY_MLDSA};
    BOOST_CHECK_EQUAL(s.Check({}, before), SCRIPT_ERR_OK);
    BOOST_CHECK_EQUAL(s.Check({}, before | SCRIPT_VERIFY_DISCOURAGE_UPGRADABLE_WITNESS_PROGRAM), SCRIPT_ERR_DISCOURAGE_UPGRADABLE_WITNESS_PROGRAM);
    BOOST_CHECK_EQUAL(s.Check({}, before | SCRIPT_VERIFY_VAULT), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);

    std::vector<Bytes> solutions;
    BOOST_CHECK_EQUAL(GetTxnOutputType(Solver(k.Script(), solutions)), "witness_v5_vault");
    BOOST_CHECK(IsQuantumSafeOutput(k.Script()));
    BOOST_CHECK(HasVaultOutput(CTransaction{s.tx}));
    BOOST_CHECK(!HasVaultOutput(CTransaction{Spend{CScript{} << OP_2 << k.Program()}.tx}));
}

BOOST_AUTO_TEST_CASE(vault_address)
{
    SelectParams(ChainType::MAIN);
    const Keys k{7};
    const CTxDestination dest{WitnessUnknown{5, k.Program()}};
    const std::string address{EncodeDestination(dest)};
    BOOST_TEST_MESSAGE("vault address: " << address);
    BOOST_CHECK_EQUAL(address.substr(0, 5), "gem2z");
    BOOST_CHECK_EQUAL(address.size(), EncodeDestination(WitnessUnknown{2, k.Program()}).size());
    BOOST_CHECK(DecodeDestination(address) == dest);
    BOOST_CHECK(GetScriptForDestination(DecodeDestination(address)) == k.Script());
    BOOST_CHECK(DecodeDestination(ToUpper(address)) == dest);

    // Any one wrong character, the digit included.
    const std::string all{"qpzry9x8gf2tvdw0s3jn54khce6mua7l1bio"};
    for (size_t pos{0}; pos < address.size(); ++pos) {
        for (const char c : all) {
            if (c == address[pos]) continue;
            std::string bad{address};
            bad[pos] = c;
            BOOST_CHECK_MESSAGE(!IsValidDestinationString(bad), bad);
        }
        std::string shorter{address};
        shorter.erase(pos, 1);
        BOOST_CHECK(!IsValidDestinationString(shorter));
    }
    // The same key hash as gem1z..., and other ways to write the same output.
    const std::string plain{EncodeDestination(WitnessUnknown{2, k.Program()})};
    BOOST_CHECK(!IsValidDestinationString("gem1z" + address.substr(5)));
    BOOST_CHECK(!IsValidDestinationString("gem2z" + plain.substr(5)));
    BOOST_CHECK(!IsValidDestinationString("gem21z" + address.substr(5)));
    Bytes symbols{5};
    const Bytes program{k.Program()};
    ConvertBits<8, 5, true>([&](unsigned char c) { symbols.push_back(c); }, program.begin(), program.end());
    for (const char* hrp : {"gem", "gem2"}) BOOST_CHECK(!IsValidDestinationString(bech32::Encode(bech32::Encoding::BECH32M, hrp, symbols)));

    // Every network has its own.
    for (const auto& [type, start] : {std::pair{ChainType::TESTNET, "tgem2z"}, std::pair{ChainType::REGTEST, "gemrt2z"}}) {
        SelectParams(type);
        BOOST_CHECK(!IsValidDestinationString(address));
        const std::string own{EncodeDestination(dest)};
        BOOST_CHECK(own.starts_with(start));
        BOOST_CHECK(DecodeDestination(own) == dest);
    }
    SelectParams(ChainType::MAIN);
}

BOOST_AUTO_TEST_SUITE_END()
