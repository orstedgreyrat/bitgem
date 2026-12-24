// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/crypto/mldsa.h>
#include <crypto/sha256.h>
#include <primitives/transaction.h>
#include <script/interpreter.h>
#include <script/script.h>
#include <script/script_error.h>
#include <test/util/random.h>
#include <test/util/setup_common.h>
#include <util/strencodings.h>

#include <mldsa_native.h>

#include <boost/test/unit_test.hpp>

#include <array>
#include <vector>

BOOST_FIXTURE_TEST_SUITE(mldsa_tests, BasicTestingSetup)

namespace {
struct KeyPair {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> sec;
};

KeyPair MakeKeys(unsigned char fill)
{
    std::array<unsigned char, mldsa44::SEED_SIZE> seed;
    seed.fill(fill);
    KeyPair k;
    BOOST_REQUIRE(mldsa44::KeyPairFromSeed(seed, k.pub, k.sec));
    return k;
}

std::array<unsigned char, mldsa44::SIGNATURE_SIZE> SignWith(const KeyPair& k, std::span<const unsigned char> msg, unsigned char rnd = 0)
{
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random;
    random.fill(rnd);
    std::array<unsigned char, mldsa44::SIGNATURE_SIZE> sig;
    BOOST_REQUIRE(mldsa44::Sign(sig, msg, k.sec, random));
    return sig;
}

std::string Sha256Hex(std::span<const unsigned char> data)
{
    std::array<unsigned char, CSHA256::OUTPUT_SIZE> out;
    CSHA256().Write(data.data(), data.size()).Finalize(out.data());
    return HexStr(out);
}
} // namespace

BOOST_AUTO_TEST_CASE(keys_from_seed)
{
    const KeyPair a{MakeKeys(1)}, a2{MakeKeys(1)}, b{MakeKeys(2)};
    BOOST_CHECK(a.pub == a2.pub && a.sec == a2.sec);
    BOOST_CHECK(a.pub != b.pub);
    // Pinned, so that a change of the library that changes keys is noticed.
    BOOST_CHECK_EQUAL(Sha256Hex(a.pub), "bc7f72c940225e3998067ebef1d7cd2cad938de8f70b34c515a81d9efacac204");
    BOOST_TEST_MESSAGE("public key of seed 0x01..: sha256 " << Sha256Hex(a.pub));
}

BOOST_AUTO_TEST_CASE(sign_and_verify)
{
    const KeyPair k{MakeKeys(7)}, other{MakeKeys(8)};
    const std::vector<unsigned char> msg{m_rng.randbytes(32)};
    auto sig{SignWith(k, msg)};
    BOOST_CHECK(mldsa44::Verify(sig, msg, k.pub));

    // Deterministic with the same randomness, different with other randomness.
    BOOST_CHECK(SignWith(k, msg) == sig);
    const auto hedged{SignWith(k, msg, 0x55)};
    BOOST_CHECK(hedged != sig);
    BOOST_CHECK(mldsa44::Verify(hedged, msg, k.pub));

    // Wrong key, changed message, changed signature.
    BOOST_CHECK(!mldsa44::Verify(sig, msg, other.pub));
    std::vector<unsigned char> changed{msg};
    changed[0] ^= 1;
    BOOST_CHECK(!mldsa44::Verify(sig, changed, k.pub));
    for (size_t pos : {size_t{0}, size_t{1000}, mldsa44::SIGNATURE_SIZE - 1}) {
        auto bad{sig};
        bad[pos] ^= 0x10;
        BOOST_CHECK(!mldsa44::Verify(bad, msg, k.pub));
    }

    // Wrong sizes are simply invalid.
    BOOST_CHECK(!mldsa44::Verify(std::span{sig}.first(mldsa44::SIGNATURE_SIZE - 1), msg, k.pub));
    BOOST_CHECK(!mldsa44::Verify(sig, msg, std::span{k.pub}.first(32)));
    BOOST_CHECK(!mldsa44::Verify({}, msg, k.pub));
}

BOOST_AUTO_TEST_CASE(context_separates_bitgem)
{
    // A plain ML-DSA signature (empty context) of the same message is not a
    // Bitgem signature, and a Bitgem signature is not a plain one.
    const KeyPair k{MakeKeys(9)};
    const std::vector<unsigned char> msg{1, 2, 3};
    const std::array<uint8_t, 2> empty_context{0, 0};
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random{};
    std::array<unsigned char, mldsa44::SIGNATURE_SIZE> plain;
    BOOST_REQUIRE_EQUAL(bitgem_mldsa44_signature_internal(plain.data(), msg.data(), msg.size(), empty_context.data(), empty_context.size(), random.data(), k.sec.data(), 0), 0);
    BOOST_CHECK(!mldsa44::Verify(plain, msg, k.pub));
    const auto bitgem{SignWith(k, msg)};
    BOOST_CHECK(bitgem_mldsa44_verify_internal(bitgem.data(), msg.data(), msg.size(), empty_context.data(), empty_context.size(), k.pub.data(), 0) != 0);
    BOOST_CHECK(mldsa44::Verify(bitgem, msg, k.pub));
}

namespace {
CScript MLDSAOutputScript(std::span<const unsigned char> pub)
{
    std::vector<unsigned char> hash(CSHA256::OUTPUT_SIZE);
    CSHA256().Write(pub.data(), pub.size()).Finalize(hash.data());
    return CScript{} << OP_2 << hash;
}

struct Spend {
    CMutableTransaction tx;
    std::vector<CTxOut> spent;
};

Spend MakeSpend(const CScript& script_pubkey, CAmount amount)
{
    Spend s;
    s.tx.version = 2;
    s.tx.vin.emplace_back(COutPoint{Txid::FromUint256(uint256::ONE), 0});
    s.tx.vout.emplace_back(amount - 1000, script_pubkey);
    s.spent.emplace_back(amount, script_pubkey);
    return s;
}

std::vector<unsigned char> SignSpend(const Spend& s, const KeyPair& k, uint8_t hash_type = SIGHASH_DEFAULT, const std::vector<unsigned char>* call = nullptr)
{
    PrecomputedTransactionData txdata;
    txdata.Init(s.tx, std::vector<CTxOut>{s.spent}, /*force=*/true);
    ScriptExecutionData execdata;
    execdata.m_annex_init = true;
    execdata.m_annex_present = call != nullptr;
    if (call) execdata.m_annex_hash = (HashWriter{} << *call).GetSHA256();
    uint256 sighash;
    BOOST_REQUIRE(SignatureHashSchnorr(sighash, execdata, s.tx, 0, hash_type, SigVersion::WITNESS_V2_MLDSA, txdata, MissingDataBehavior::FAIL));
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random{};
    std::array<unsigned char, mldsa44::SIGNATURE_SIZE> sig;
    BOOST_REQUIRE(mldsa44::Sign(sig, sighash, k.sec, random));
    std::vector<unsigned char> out{sig.begin(), sig.end()};
    if (hash_type != SIGHASH_DEFAULT) out.push_back(hash_type);
    return out;
}

ScriptError Check(const Spend& s, const std::vector<std::vector<unsigned char>>& witness, script_verify_flags flags = SCRIPT_VERIFY_P2SH | SCRIPT_VERIFY_WITNESS | SCRIPT_VERIFY_TAPROOT | SCRIPT_VERIFY_MLDSA | SCRIPT_VERIFY_CHECKLOCKTIMEVERIFY | SCRIPT_VERIFY_CHECKSEQUENCEVERIFY)
{
    CMutableTransaction tx{s.tx};
    tx.vin[0].scriptWitness = CScriptWitness{witness};
    PrecomputedTransactionData txdata;
    txdata.Init(tx, std::vector<CTxOut>{s.spent});
    ScriptError err{SCRIPT_ERR_UNKNOWN_ERROR};
    VerifyScript(tx.vin[0].scriptSig, s.spent[0].scriptPubKey, &tx.vin[0].scriptWitness, flags,
                 MutableTransactionSignatureChecker{&tx, 0, s.spent[0].nValue, txdata, MissingDataBehavior::FAIL}, &err);
    return err;
}
} // namespace

BOOST_AUTO_TEST_CASE(witness_v2_spend)
{
    const KeyPair k{MakeKeys(11)}, other{MakeKeys(12)};
    const CScript spk{MLDSAOutputScript(k.pub)};
    BOOST_CHECK_EQUAL(spk.size(), 2 + WITNESS_V2_MLDSA_SIZE);
    const Spend s{MakeSpend(spk, 50 * COIN)};
    const std::vector<unsigned char> pub{k.pub.begin(), k.pub.end()};
    const auto sig{SignSpend(s, k)};

    BOOST_CHECK_EQUAL(Check(s, {sig, pub}), SCRIPT_ERR_OK);
    // An explicit hash type is allowed, but SIGHASH_DEFAULT must not be written out.
    BOOST_CHECK_EQUAL(Check(s, {SignSpend(s, k, SIGHASH_ALL), pub}), SCRIPT_ERR_OK);
    auto explicit_default{sig};
    explicit_default.push_back(SIGHASH_DEFAULT);
    BOOST_CHECK_EQUAL(Check(s, {explicit_default, pub}), SCRIPT_ERR_MLDSA_SIG_HASHTYPE);

    // A forged signature, a signature of another key, a key that does not match.
    auto forged{sig};
    forged[100] ^= 1;
    BOOST_CHECK_EQUAL(Check(s, {forged, pub}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(Check(s, {SignSpend(s, other), pub}), SCRIPT_ERR_MLDSA_SIG);
    const std::vector<unsigned char> other_pub{other.pub.begin(), other.pub.end()};
    BOOST_CHECK_EQUAL(Check(s, {SignSpend(s, other), other_pub}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);

    // Wrong shapes of the witness.
    BOOST_CHECK_EQUAL(Check(s, {sig}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(Check(s, {sig, pub, {}, {}}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);

    // A third item is the data of a contract call, and the signature covers it.
    BOOST_CHECK_EQUAL(Check(s, {sig, pub, {}}), SCRIPT_ERR_MLDSA_SIG);
    const std::vector<unsigned char> call{1, 2, 3};
    const auto call_sig{SignSpend(s, k, SIGHASH_DEFAULT, &call)};
    BOOST_CHECK_EQUAL(Check(s, {call_sig, pub, call}), SCRIPT_ERR_OK);
    BOOST_CHECK_EQUAL(Check(s, {call_sig, pub, {1, 2, 4}}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(Check(s, {call_sig, pub}), SCRIPT_ERR_MLDSA_SIG);
    BOOST_CHECK_EQUAL(Check(s, {std::vector<unsigned char>(64), pub}), SCRIPT_ERR_MLDSA_SIG_SIZE);

    // The signature covers the amount being spent and the outputs.
    Spend more{s};
    more.spent[0].nValue += 1;
    BOOST_CHECK_EQUAL(Check(more, {sig, pub}), SCRIPT_ERR_MLDSA_SIG);
    Spend paid_elsewhere{s};
    paid_elsewhere.tx.vout[0].nValue -= 1;
    BOOST_CHECK_EQUAL(Check(paid_elsewhere, {sig, pub}), SCRIPT_ERR_MLDSA_SIG);

    // Without the rule, witness v2 is unknown and spendable by anyone (soft fork rule of BIP 141).
    BOOST_CHECK_EQUAL(Check(s, {forged, pub}, SCRIPT_VERIFY_P2SH | SCRIPT_VERIFY_WITNESS | SCRIPT_VERIFY_TAPROOT), SCRIPT_ERR_OK);
}

namespace {
std::vector<unsigned char> Sha256Of(std::span<const unsigned char> data)
{
    std::vector<unsigned char> out(CSHA256::OUTPUT_SIZE);
    CSHA256().Write(data.data(), data.size()).Finalize(out.data());
    return out;
}

CScript ScriptOutput(const CScript& script)
{
    return CScript{} << OP_3 << Sha256Of(script);
}

//! The swap lock of docs/SWAP.md: the claimer with the secret, or the refunder after the time limit.
CScript SwapScript(std::span<const unsigned char> secret_hash, std::span<const unsigned char> claim_pub, std::span<const unsigned char> refund_pub, int64_t locktime)
{
    return CScript{} << OP_IF
                     << OP_SHA256 << std::vector<unsigned char>(secret_hash.begin(), secret_hash.end()) << OP_EQUALVERIFY
                     << OP_DUP << OP_SHA256 << Sha256Of(claim_pub)
                     << OP_ELSE
                     << locktime << OP_CHECKLOCKTIMEVERIFY << OP_DROP
                     << OP_DUP << OP_SHA256 << Sha256Of(refund_pub)
                     << OP_ENDIF
                     << OP_EQUALVERIFY << OP_CHECKSIG;
}

std::vector<unsigned char> SignScriptSpend(const Spend& s, const KeyPair& k, const CScript& script)
{
    PrecomputedTransactionData txdata;
    txdata.Init(s.tx, std::vector<CTxOut>{s.spent}, /*force=*/true);
    ScriptExecutionData execdata;
    execdata.m_annex_init = true;
    execdata.m_annex_present = false;
    const auto h{Sha256Of(script)};
    std::copy(h.begin(), h.end(), execdata.m_tapleaf_hash.begin());
    execdata.m_tapleaf_hash_init = true;
    execdata.m_codeseparator_pos = 0xFFFFFFFFUL;
    execdata.m_codeseparator_pos_init = true;
    uint256 sighash;
    BOOST_REQUIRE(SignatureHashSchnorr(sighash, execdata, s.tx, 0, SIGHASH_DEFAULT, SigVersion::WITNESS_V3_MLDSA_SCRIPT, txdata, MissingDataBehavior::FAIL));
    std::array<unsigned char, mldsa44::RANDOM_SIZE> random{};
    std::array<unsigned char, mldsa44::SIGNATURE_SIZE> sig;
    BOOST_REQUIRE(mldsa44::Sign(sig, sighash, k.sec, random));
    return {sig.begin(), sig.end()};
}

std::vector<unsigned char> Bytes(const CScript& script) { return {script.begin(), script.end()}; }
} // namespace

BOOST_AUTO_TEST_CASE(witness_v3_swap)
{
    const KeyPair bob{MakeKeys(21)}, alice{MakeKeys(22)}, eve{MakeKeys(23)};
    const std::vector<unsigned char> bob_pub{bob.pub.begin(), bob.pub.end()}, alice_pub{alice.pub.begin(), alice.pub.end()}, eve_pub{eve.pub.begin(), eve.pub.end()};
    const std::vector<unsigned char> secret(32, 0x5a);
    const auto secret_hash{Sha256Of(secret)};
    constexpr int64_t LIMIT{1000};
    const CScript script{SwapScript(secret_hash, bob_pub, alice_pub, LIMIT)};
    const CScript spk{ScriptOutput(script)};
    BOOST_CHECK_EQUAL(spk.size(), 2 + WITNESS_V3_MLDSA_SCRIPT_SIZE);
    BOOST_CHECK(script.size() < 120);
    const std::vector<unsigned char> one{1}, zero{};

    // Bob claims with the secret.
    Spend claim{MakeSpend(spk, 10 * COIN)};
    claim.tx.vin[0].nSequence = CTxIn::SEQUENCE_FINAL - 1;
    const auto bob_sig{SignScriptSpend(claim, bob, script)};
    BOOST_CHECK_EQUAL(Check(claim, {bob_sig, bob_pub, secret, one, Bytes(script)}), SCRIPT_ERR_OK);
    // A wrong secret, Eve with the secret, a forged signature, a key of the wrong size.
    std::vector<unsigned char> wrong_secret{secret};
    wrong_secret[0] ^= 1;
    BOOST_CHECK_EQUAL(Check(claim, {bob_sig, bob_pub, wrong_secret, one, Bytes(script)}), SCRIPT_ERR_EQUALVERIFY);
    BOOST_CHECK_EQUAL(Check(claim, {SignScriptSpend(claim, eve, script), eve_pub, secret, one, Bytes(script)}), SCRIPT_ERR_EQUALVERIFY);
    auto forged{bob_sig};
    forged[200] ^= 1;
    BOOST_CHECK_EQUAL(Check(claim, {forged, bob_pub, secret, one, Bytes(script)}), SCRIPT_ERR_MLDSA_SIG);
    // The signature belongs to this script: one made for another script does not count.
    const CScript other_script{SwapScript(secret_hash, bob_pub, alice_pub, LIMIT + 1)};
    BOOST_CHECK_EQUAL(Check(claim, {SignScriptSpend(claim, bob, other_script), bob_pub, secret, one, Bytes(script)}), SCRIPT_ERR_MLDSA_SIG);
    // The script must be the one of the output.
    BOOST_CHECK_EQUAL(Check(claim, {bob_sig, bob_pub, secret, one, Bytes(other_script)}), SCRIPT_ERR_WITNESS_PROGRAM_MISMATCH);
    BOOST_CHECK_EQUAL(Check(claim, {}), SCRIPT_ERR_WITNESS_PROGRAM_WITNESS_EMPTY);
    // OP_IF takes exactly 1 or empty, as in tapscript.
    BOOST_CHECK_EQUAL(Check(claim, {bob_sig, bob_pub, secret, std::vector<unsigned char>{2}, Bytes(script)}), SCRIPT_ERR_TAPSCRIPT_MINIMALIF);

    // Alice takes the coins back, only after the time limit.
    Spend refund{MakeSpend(spk, 10 * COIN)};
    refund.tx.vin[0].nSequence = CTxIn::SEQUENCE_FINAL - 1;
    refund.tx.nLockTime = LIMIT;
    BOOST_CHECK_EQUAL(Check(refund, {SignScriptSpend(refund, alice, script), alice_pub, zero, Bytes(script)}), SCRIPT_ERR_OK);
    BOOST_CHECK_EQUAL(Check(refund, {SignScriptSpend(refund, bob, script), bob_pub, zero, Bytes(script)}), SCRIPT_ERR_EQUALVERIFY);
    Spend early{refund};
    early.tx.nLockTime = LIMIT - 1;
    BOOST_CHECK_EQUAL(Check(early, {SignScriptSpend(early, alice, script), alice_pub, zero, Bytes(script)}), SCRIPT_ERR_UNSATISFIED_LOCKTIME);

    // Items up to 4,000 bytes, a key of another size fails.
    const CScript check_only{CScript{} << OP_CHECKSIG};
    const Spend plain{MakeSpend(ScriptOutput(check_only), COIN)};
    BOOST_CHECK_EQUAL(Check(plain, {SignScriptSpend(plain, bob, check_only), bob_pub, Bytes(check_only)}), SCRIPT_ERR_OK);
    std::vector<unsigned char> short_pub{bob_pub.begin(), bob_pub.end() - 1};
    BOOST_CHECK_EQUAL(Check(plain, {SignScriptSpend(plain, bob, check_only), short_pub, Bytes(check_only)}), SCRIPT_ERR_MLDSA_PUBKEY_SIZE);
    BOOST_CHECK_EQUAL(Check(plain, {std::vector<unsigned char>(4001), bob_pub, Bytes(check_only)}), SCRIPT_ERR_PUSH_SIZE);
    // An empty signature is a plain "no".
    BOOST_CHECK_EQUAL(Check(plain, {zero, bob_pub, Bytes(check_only)}), SCRIPT_ERR_EVAL_FALSE);

    // One signature copied with OP_DUP cannot buy many expensive checks.
    CScript many;
    for (int i{0}; i < 8; ++i) many << OP_2DUP << OP_CHECKSIGVERIFY;
    many << OP_CHECKSIG;
    const Spend dup{MakeSpend(ScriptOutput(many), COIN)};
    BOOST_CHECK_EQUAL(Check(dup, {SignScriptSpend(dup, bob, many), bob_pub, Bytes(many)}), SCRIPT_ERR_TAPSCRIPT_VALIDATION_WEIGHT);

    // Several signatures (here two of two): OP_CHECKSIGADD, as in tapscript; OP_CHECKMULTISIG is not available.
    CScript two_of_two;
    two_of_two << OP_DUP << OP_SHA256 << Sha256Of(alice_pub) << OP_EQUALVERIFY << OP_CHECKSIG
                 << OP_TOALTSTACK
                 << OP_DUP << OP_SHA256 << Sha256Of(bob_pub) << OP_EQUALVERIFY << OP_FROMALTSTACK << OP_SWAP << OP_CHECKSIGADD
                 << OP_2 << OP_NUMEQUAL;
    const Spend team{MakeSpend(ScriptOutput(two_of_two), COIN)};
    BOOST_CHECK_EQUAL(Check(team, {SignScriptSpend(team, bob, two_of_two), bob_pub, SignScriptSpend(team, alice, two_of_two), alice_pub, Bytes(two_of_two)}), SCRIPT_ERR_OK);
    BOOST_CHECK_EQUAL(Check(team, {zero, bob_pub, SignScriptSpend(team, alice, two_of_two), alice_pub, Bytes(two_of_two)}), SCRIPT_ERR_EVAL_FALSE);
    const CScript multisig{CScript{} << OP_1 << OP_1 << OP_CHECKMULTISIG};
    const Spend old{MakeSpend(ScriptOutput(multisig), COIN)};
    BOOST_CHECK_EQUAL(Check(old, {Bytes(multisig)}), SCRIPT_ERR_TAPSCRIPT_CHECKMULTISIG);

    // Without the rule, witness v3 is unknown and spendable by anyone (soft fork rule of BIP 141).
    BOOST_CHECK_EQUAL(Check(claim, {forged, bob_pub, secret, one, Bytes(script)}, SCRIPT_VERIFY_P2SH | SCRIPT_VERIFY_WITNESS | SCRIPT_VERIFY_TAPROOT), SCRIPT_ERR_OK);
}

BOOST_AUTO_TEST_SUITE_END()
