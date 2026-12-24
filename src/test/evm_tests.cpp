// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// First step of smart contracts (docs/CONTRACTS.md): the evmone interpreter is
// part of the build and runs contract code. The host here is EVMC's test host;
// Bitgem's own account state comes next.

#include <bitgem/crypto/mldsa.h>
#include <bitgem/evm/executor.h>
#include <crypto/sha256.h>

#include <evmc/evmc.hpp>
#include <evmc/mocked_host.hpp>
#include <evmone/create_address.hpp>
#include <evmone/evmone.h>

#include <boost/test/unit_test.hpp>

#include <string>
#include <vector>

namespace {

using evmc::literals::operator""_address;
using evmc::literals::operator""_bytes32;

std::vector<uint8_t> Hex(const std::string& s)
{
    std::vector<uint8_t> r;
    for (size_t i = 0; i + 1 < s.size(); i += 2) r.push_back(uint8_t(std::stoi(s.substr(i, 2), nullptr, 16)));
    return r;
}

struct Run {
    evmc_status_code status;
    std::vector<uint8_t> output;
    int64_t gas_used;
};

Run Call(evmc::VM& vm, evmc::MockedHost& host, const evmc::address& contract, const std::vector<uint8_t>& code, int64_t gas = 100000)
{
    evmc_message msg{};
    msg.kind = EVMC_CALL;
    msg.gas = gas;
    msg.recipient = contract;
    msg.code_address = contract;
    msg.sender = 0x00000000000000000000000000000000000000a1_address;
    auto r = vm.execute(host, EVMC_LATEST_STABLE_REVISION, msg, code.data(), code.size());
    return {r.status_code, std::vector<uint8_t>(r.output_data, r.output_data + r.output_size), gas - r.gas_left};
}

} // namespace

BOOST_AUTO_TEST_SUITE(evm_tests)

BOOST_AUTO_TEST_CASE(evmone_runs_a_counter)
{
    evmc::VM vm{evmc_create_evmone()};
    BOOST_REQUIRE(vm);
    BOOST_CHECK_EQUAL(std::string(vm.name()), "evmone");

    // slot0 = slot0 + 1; return slot0
    // PUSH1 0 SLOAD PUSH1 1 ADD DUP1 PUSH1 0 SSTORE PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
    const auto code = Hex("600054600101806000556000526020" "6000f3");
    const auto contract = 0x00000000000000000000000000000000000000c0_address;
    evmc::MockedHost host;
    host.accounts[contract].code = evmc::bytes(code.begin(), code.end());

    for (uint8_t n = 1; n <= 3; ++n) {
        const auto r = Call(vm, host, contract, code);
        BOOST_REQUIRE_EQUAL(r.status, EVMC_SUCCESS);
        BOOST_REQUIRE_EQUAL(r.output.size(), 32U);
        BOOST_CHECK_EQUAL(r.output[31], n);
        BOOST_CHECK(r.gas_used > 0);
    }
    BOOST_CHECK(host.accounts[contract].storage[0x00_bytes32].current == 0x03_bytes32);
}

BOOST_AUTO_TEST_CASE(evmone_keccak_and_limits)
{
    evmc::VM vm{evmc_create_evmone()};
    evmc::MockedHost host;
    const auto contract = 0x00000000000000000000000000000000000000c1_address;

    // KECCAK256 of nothing: PUSH1 0 PUSH1 0 SHA3 PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
    const auto hash = Call(vm, host, contract, Hex("600060002060005260206000f3"));
    BOOST_REQUIRE_EQUAL(hash.status, EVMC_SUCCESS);
    const auto want = Hex("c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470");
    BOOST_CHECK(hash.output == want);

    // An endless loop stops when its gas runs out: JUMPDEST PUSH1 0 JUMP
    const auto loop = Call(vm, host, contract, Hex("5b600056"), 10000);
    BOOST_CHECK_EQUAL(loop.status, EVMC_OUT_OF_GAS);
    BOOST_CHECK_EQUAL(loop.gas_used, 10000);

    // REVERT keeps nothing: PUSH1 1 PUSH1 0 SSTORE PUSH1 0 PUSH1 0 REVERT
    const auto revert = Call(vm, host, contract, Hex("600160005560006000fd"));
    BOOST_CHECK_EQUAL(revert.status, EVMC_REVERT);

    // An unknown instruction fails.
    BOOST_CHECK_EQUAL(Call(vm, host, contract, Hex("0c")).status, EVMC_UNDEFINED_INSTRUCTION);
}

// --- Bitgem's own account state and calls ---

namespace {

using namespace gemevm;
constexpr CAmount GEM{100'000'000};
constexpr auto ALICE = 0x00000000000000000000000000000000000a11ce_address;

// A contract: no input adds 1 to slot 0, any input clears slot 0.
//   CALLDATASIZE PUSH1 14 JUMPI  PUSH1 0 SLOAD PUSH1 1 ADD PUSH1 0 SSTORE STOP
//   JUMPDEST PUSH1 0 PUSH1 0 SSTORE STOP
const std::string RUNTIME{"36600e57" "60005460010160005500" "5b600060005500"};
// Copies the 21 bytes after itself into memory and returns them as the code.
const std::string DEPLOY{"6015600c60003960156000f3" + RUNTIME};

Block TestBlock() { return {.height = 10, .time = 1'800'000'000, .chain_id = 0x47454d}; }

/** A call that brings in `value` new GEM and sends them on. */
Receipt Do(State& s, const address& to, CAmount value, const std::string& input, int64_t gas = 1'000'000, const address& from = ALICE, std::optional<CAmount> send = {})
{
    return Execute(s, TestBlock(), {.sender = from, .to = to, .gem_in = value, .value = send.value_or(value), .gas_limit = gas, .gas_price = 0, .input = Hex(input)});
}

/** GEM that came in, less what left, is what accounts and deposits hold. */
void CheckBooks(const State& s, CAmount in)
{
    CAmount held = s.Deposits();
    for (const auto& [a, x] : s.Accounts()) held += x.balance;
    BOOST_CHECK_EQUAL(held, in);
    BOOST_CHECK_EQUAL(s.Deposits(), CAmount(s.Bytes()) * DEPOSIT_PER_BYTE);
}

} // namespace

BOOST_AUTO_TEST_CASE(gem_moves_in_and_pays_the_account_deposit)
{
    State s;
    auto r = Do(s, ALICE, GEM, "");
    BOOST_REQUIRE(r.valid);
    BOOST_CHECK(r.outcome == Outcome::SUCCESS);
    BOOST_CHECK_EQUAL(r.deposit, CAmount(ACCOUNT_BYTES) * DEPOSIT_PER_BYTE); // 0.01 GEM
    BOOST_CHECK_EQUAL(s.Balance(ALICE), GEM - GEM / 100);
    BOOST_CHECK_EQUAL(r.gas_used, 21'000);
    CheckBooks(s, GEM);

    // Too little to pay for a new account: no block may hold it, and nothing changes.
    const auto bob = 0x0000000000000000000000000000000000000b0b_address;
    const auto small = Do(s, bob, GEM / 100 - 1, "", 1'000'000, bob);
    BOOST_CHECK(!small.valid);
    BOOST_CHECK(!s.Exists(bob));
    CheckBooks(s, GEM);

    // Gas below the cost of a call is invalid.
    BOOST_CHECK(!Do(s, ALICE, 0, "", 20'999).valid);
}

BOOST_AUTO_TEST_CASE(contract_storage_deposit_comes_back)
{
    State s;
    Do(s, ALICE, GEM, "");
    const auto made = Do(s, {}, 0, DEPLOY);
    BOOST_REQUIRE(made.valid);
    BOOST_REQUIRE(made.outcome == Outcome::SUCCESS);
    const auto c = made.created;
    BOOST_CHECK(c == evmone::compute_create_address(ALICE, 1));
    BOOST_CHECK_EQUAL(s.CodeOf(c).size(), 21U);
    BOOST_CHECK_EQUAL(made.deposit, CAmount(ACCOUNT_BYTES + 21) * DEPOSIT_PER_BYTE);

    // The first slot holds a deposit of 64 bytes, the next calls none.
    const auto one = Do(s, c, 0, "");
    BOOST_CHECK(one.outcome == Outcome::SUCCESS);
    BOOST_CHECK_EQUAL(one.deposit, CAmount(SLOT_BYTES) * DEPOSIT_PER_BYTE);
    BOOST_CHECK_EQUAL(Do(s, c, 0, "").deposit, 0);
    BOOST_CHECK(s.Storage(c, {}) == evmc::bytes32{2});
    CheckBooks(s, GEM);

    // Clearing it gives the deposit back to whoever clears it.
    const CAmount before = s.Balance(ALICE);
    const auto clear = Do(s, c, 0, "01");
    BOOST_CHECK(clear.outcome == Outcome::SUCCESS);
    BOOST_CHECK_EQUAL(clear.deposit, -CAmount(SLOT_BYTES) * DEPOSIT_PER_BYTE);
    BOOST_CHECK_EQUAL(s.Balance(ALICE), before + CAmount(SLOT_BYTES) * DEPOSIT_PER_BYTE);
    BOOST_CHECK(s.Storage(c, {}) == evmc::bytes32{});
    CheckBooks(s, GEM);
}

BOOST_AUTO_TEST_CASE(a_contract_deletes_itself_when_its_storage_is_empty)
{
    State s;
    Do(s, ALICE, GEM, "");
    // Code "CALLER SELFDESTRUCT": it gives its GEM to whoever calls and asks to be deleted.
    const auto made = Do(s, {}, GEM / 10, "6133ff6000526002601ef3");
    BOOST_REQUIRE(made.outcome == Outcome::SUCCESS);
    const auto c = made.created;
    BOOST_CHECK_EQUAL(s.Balance(c), GEM / 10);
    const uint64_t bytes = s.Bytes();
    const uint256 root = s.Root();

    const CAmount before = s.Balance(ALICE);
    const auto del = Do(s, c, 0, "");
    BOOST_REQUIRE(del.outcome == Outcome::SUCCESS);
    BOOST_CHECK(s.Closed(c));
    BOOST_CHECK(s.CodeOf(c).empty());
    BOOST_CHECK_EQUAL(s.Balance(c), 0);
    // The deposit of the code and the account comes back, less what the closed address keeps.
    const CAmount back = CAmount(ACCOUNT_BYTES + 2 - CLOSED_BYTES) * DEPOSIT_PER_BYTE;
    BOOST_CHECK_EQUAL(del.deposit, -back);
    BOOST_CHECK_EQUAL(s.Bytes(), bytes - (ACCOUNT_BYTES + 2 - CLOSED_BYTES));
    BOOST_CHECK_EQUAL(s.Balance(ALICE), before + GEM / 10 + back);
    BOOST_CHECK(s.Root() != root);
    CheckBooks(s, GEM + GEM / 10);

    // A closed address takes no GEM: the call fails and they stay with the caller.
    const auto send = Do(s, c, GEM / 100, "");
    BOOST_CHECK(send.outcome == Outcome::FAILED);
    BOOST_CHECK_EQUAL(s.Balance(c), 0);
    BOOST_CHECK(s.Closed(c));
    CheckBooks(s, GEM + GEM / 10 + GEM / 100);

    // With storage left it is not deleted; only its GEM move.
    const auto kept = Do(s, {}, GEM / 10, "60016000556133ff6000526002601ef3");
    BOOST_REQUIRE(kept.outcome == Outcome::SUCCESS);
    BOOST_REQUIRE(Do(s, kept.created, 0, "").outcome == Outcome::SUCCESS);
    BOOST_CHECK(!s.Closed(kept.created));
    BOOST_CHECK_EQUAL(s.CodeOf(kept.created).size(), 2U);
    BOOST_CHECK_EQUAL(s.Balance(kept.created), 0);
    CheckBooks(s, GEM + GEM / 5 + GEM / 100);

    // The closed address survives the disk and the state root.
    State copy;
    for (const auto& [a, x] : s.Accounts()) copy.Load(a, x);
    for (const auto& [a, slots] : s.Slots()) for (const auto& [k, v] : slots) copy.LoadSlot(a, k, v);
    copy.LoadTotals(s.Deposits());
    BOOST_CHECK(copy.Closed(c));
    BOOST_CHECK_EQUAL(copy.Bytes(), s.Bytes());
    BOOST_CHECK(copy.Root() == s.Root());
}

BOOST_AUTO_TEST_CASE(failed_calls_change_nothing)
{
    State s;
    Do(s, ALICE, GEM, "");
    const uint64_t bytes = s.Bytes();
    // Contract code that stores a slot and then reverts.
    const auto r = Do(s, {}, GEM / 2, "600160005560006000fd");
    BOOST_REQUIRE(r.valid);
    BOOST_CHECK(r.outcome == Outcome::FAILED);
    BOOST_CHECK_EQUAL(r.status, EVMC_REVERT);
    BOOST_CHECK_EQUAL(s.Bytes(), bytes);
    BOOST_CHECK(!s.Exists(evmone::compute_create_address(ALICE, 1)));
    BOOST_CHECK_EQUAL(s.Nonce(ALICE), 2U);
    // The value of a failed call stays with the caller.
    BOOST_CHECK_EQUAL(s.Balance(ALICE), GEM + GEM / 2 - GEM / 100);
    CheckBooks(s, GEM + GEM / 2);

    // Running out of gas spends all of it.
    const auto loop = Do(s, {}, 0, "5b600056", 100'000);
    BOOST_CHECK(loop.outcome == Outcome::FAILED);
    BOOST_CHECK_EQUAL(loop.gas_used, 100'000);
}

BOOST_AUTO_TEST_CASE(deposit_missing_undoes_the_call)
{
    State s;
    // Exactly the deposit of the new account, nothing left for a contract.
    const auto in = Do(s, ALICE, CAmount(ACCOUNT_BYTES) * DEPOSIT_PER_BYTE, "");
    BOOST_REQUIRE(in.valid);
    BOOST_CHECK_EQUAL(s.Balance(ALICE), 0);
    const auto r = Do(s, {}, 0, DEPLOY);
    BOOST_REQUIRE(r.valid);
    BOOST_CHECK(r.outcome == Outcome::NO_DEPOSIT);
    BOOST_CHECK(!s.Exists(evmone::compute_create_address(ALICE, 1)));
    CheckBooks(s, CAmount(ACCOUNT_BYTES) * DEPOSIT_PER_BYTE);
}

BOOST_AUTO_TEST_CASE(withdraw_to_a_gem_output)
{
    State s;
    Do(s, ALICE, GEM, "");
    const std::string program(64, '7');
    // Nothing new comes in: a quarter of the balance goes out.
    const auto r = Do(s, WITHDRAW, 0, "02" + program, 1'000'000, ALICE, GEM / 4);
    BOOST_REQUIRE(r.valid);
    BOOST_CHECK(r.outcome == Outcome::SUCCESS);
    BOOST_REQUIRE_EQUAL(r.withdrawals.size(), 1U);
    BOOST_CHECK_EQUAL(r.withdrawals[0].value, GEM / 4);
    BOOST_CHECK_EQUAL(r.withdrawals[0].witness_version, 2);
    BOOST_CHECK_EQUAL(r.withdrawals[0].program.bytes[0], 0x77);
    BOOST_CHECK_EQUAL(s.Balance(ALICE), GEM - GEM / 100 - GEM / 4);
    BOOST_CHECK(!s.Exists(WITHDRAW));
    CheckBooks(s, GEM - GEM / 4);

    // Dust, a wrong version and a wrong length are refused and the GEM stay.
    BOOST_CHECK(Do(s, WITHDRAW, 0, "02" + program, 1'000'000, ALICE, MIN_WITHDRAWAL - 1).withdrawals.empty());
    BOOST_CHECK(Do(s, WITHDRAW, 0, "00" + program, 1'000'000, ALICE, GEM / 4).outcome == Outcome::FAILED);
    BOOST_CHECK(Do(s, WITHDRAW, 0, "02", 1'000'000, ALICE, GEM / 4).outcome == Outcome::FAILED);
    // More than the balance fails too.
    BOOST_CHECK(Do(s, WITHDRAW, 0, "02" + program, 1'000'000, ALICE, GEM).outcome == Outcome::FAILED);
    BOOST_CHECK_EQUAL(s.Balance(ALICE), GEM - GEM / 100 - GEM / 4);
    CheckBooks(s, GEM - GEM / 4);
}

BOOST_AUTO_TEST_CASE(built_in_contracts)
{
    State s;
    Do(s, ALICE, GEM, "");

    // ecrecover never recovers an ECDSA key on Bitgem.
    const auto ec = Do(s, ECRECOVER, 0, std::string(256, '1'));
    BOOST_CHECK(ec.outcome == Outcome::SUCCESS);
    BOOST_CHECK(ec.output.empty());

    // SHA-256 of "abc".
    const auto sha = Do(s, SHA256, 0, "616263");
    BOOST_CHECK(sha.output == Hex("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));

    // Ethereum's other built-in contracts are not part of Bitgem.
    BOOST_CHECK(Do(s, 0x0000000000000000000000000000000000000008_address, 0, "").outcome == Outcome::FAILED);

    // mldsaVerify: 1 for a good signature, 0 for a changed message.
    unsigned char seed[32]{7}, pub[mldsa44::PUBLIC_KEY_SIZE], sec[mldsa44::SECRET_KEY_SIZE], sig[mldsa44::SIGNATURE_SIZE], rnd[32]{};
    BOOST_REQUIRE(mldsa44::KeyPairFromSeed(seed, pub, sec));
    const std::vector<uint8_t> message{'p', 'a', 'y'};
    BOOST_REQUIRE(mldsa44::Sign(sig, message, sec, rnd));
    std::string input;
    auto add = [&](const unsigned char* p, size_t n) { static const char* d = "0123456789abcdef"; for (size_t i = 0; i < n; ++i) { input += d[p[i] >> 4]; input += d[p[i] & 15]; } };
    add(pub, sizeof(pub));
    add(sig, sizeof(sig));
    add(message.data(), message.size());
    const auto good = Do(s, MLDSA_VERIFY, 0, input);
    BOOST_REQUIRE_EQUAL(good.output.size(), 32U);
    BOOST_CHECK_EQUAL(good.output[31], 1);
    input.back() = input.back() == '9' ? '8' : '9';
    BOOST_CHECK_EQUAL(Do(s, MLDSA_VERIFY, 0, input).output[31], 0);
    CheckBooks(s, GEM);
}

BOOST_AUTO_TEST_SUITE_END()
