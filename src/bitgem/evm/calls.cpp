// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/evm/calls.h>

#include <crypto/sha256.h>
#include <serialize.h>
#include <streams.h>

#include <cstring>

namespace gemevm {

void AddPayouts(std::vector<Withdrawal>& withdrawals, const std::vector<std::pair<gemfinal::Owner, CAmount>>& payouts)
{
    for (const auto& [owner, value] : payouts) {
        Withdrawal w{static_cast<uint8_t>(owner.WitnessVersion()), {}, value};
        std::memcpy(w.program.bytes, owner.key.begin(), sizeof(w.program.bytes));
        withdrawals.push_back(w);
    }
}

CTransactionRef BuildSettlement(int height, const std::vector<Withdrawal>& withdrawals)
{
    CMutableTransaction tx;
    tx.version = 2;
    tx.vin.emplace_back(COutPoint{Txid{}, SETTLEMENT_INDEX}, CScript() << height);
    for (const auto& w : withdrawals) {
        CScript script;
        script << CScript::EncodeOP_N(w.witness_version) << std::vector<unsigned char>(w.program.bytes, w.program.bytes + 32);
        tx.vout.emplace_back(w.value, script);
    }
    return MakeTransactionRef(std::move(tx));
}

std::vector<unsigned char> CallItem(int64_t gas_limit, CAmount gas_price, CAmount value, const std::vector<uint8_t>& input)
{
    DataStream s;
    s << gas_limit << gas_price << value << input;
    const auto bytes = std::as_bytes(std::span{s});
    return {reinterpret_cast<const unsigned char*>(bytes.data()), reinterpret_cast<const unsigned char*>(bytes.data()) + bytes.size()};
}

address AccountOf(std::span<const unsigned char> public_key)
{
    unsigned char hash[CSHA256::OUTPUT_SIZE];
    CSHA256().Write(public_key.data(), public_key.size()).Finalize(hash);
    address a;
    std::memcpy(a.bytes, hash, sizeof(a.bytes));
    return a;
}

namespace {
bool SpendsKeyHash(const CScript& script)
{
    int version;
    std::vector<unsigned char> program;
    return script.IsWitnessProgram(version, program) && version == 2 && program.size() == 32;
}
} // namespace

std::optional<Call> ParseCall(const CTransaction& tx, const std::function<const CScript&(size_t)>& spent, std::string& error)
{
    error.clear();
    std::optional<size_t> out;
    for (size_t i = 0; i < tx.vout.size(); ++i) {
        if (!IsCallOutput(tx.vout[i].scriptPubKey)) continue;
        if (out) { error = "more than one call output"; return {}; }
        out = i;
    }
    const bool special = tx.IsCoinBase() || IsSettlement(tx);
    if (special) {
        if (out) error = "a coinbase or settlement cannot call";
        return {};
    }
    // Only the first input of a call carries a third witness item, and only if it pays with a key.
    // The spent coin is looked up only where it matters, so that other transactions cost nothing.
    for (size_t i = 0; i < tx.vin.size(); ++i) {
        const size_t items = tx.vin[i].scriptWitness.size();
        if (i == 0 && out) {
            if (!SpendsKeyHash(spent(i))) { error = "the first input of a call must spend an ML-DSA key hash"; return {}; }
            if (items != 3) { error = "a call needs its call data in the first input"; return {}; }
        } else if (items == 3 && SpendsKeyHash(spent(i))) {
            error = "call data without a call output";
            return {};
        }
    }
    if (!out) return {};

    const auto& stack = tx.vin[0].scriptWitness;
    Call call;
    call.sender = AccountOf(stack[1]);
    std::memcpy(call.to.bytes, tx.vout[*out].scriptPubKey.data() + 2, 20);
    call.gem_in = tx.vout[*out].nValue;
    try {
        SpanReader r{std::as_bytes(stack[2])};
        r >> call.gas_limit >> call.gas_price >> call.value >> call.input;
        if (!r.empty()) { error = "call data too long"; return {}; }
    } catch (const std::exception&) {
        error = "call data unreadable";
        return {};
    }
    if (call.gas_limit <= 0 || call.gas_limit > BLOCK_GAS_LIMIT) { error = "gas limit out of range"; return {}; }
    if (call.gas_price < 0 || !MoneyRange(call.value)) { error = "bad amount"; return {}; }
    if (call.gas_price < MIN_GAS_PRICE) { error = "gas price below 1 ors per gas"; return {}; }
    if (call.gas_price > 0 && call.gas_limit > MAX_MONEY / call.gas_price) { error = "gas fee too large"; return {}; }
    return call;
}

} // namespace gemevm
