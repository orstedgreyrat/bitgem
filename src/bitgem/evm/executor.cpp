// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/evm/executor.h>

#include <bitgem/crypto/mldsa.h>
#include <crypto/ripemd160.h>
#include <crypto/sha256.h>

#include <evmone/create_address.hpp>
#include <evmone/evmone.h>

#include <algorithm>
#include <cstring>

namespace gemevm {

namespace {

evmc::uint256be ToWord(CAmount v)
{
    evmc::uint256be r{};
    for (int i = 0; i < 8; ++i) r.bytes[31 - i] = uint8_t(uint64_t(v) >> (8 * i));
    return r;
}

/** The value of a message in ors, or nothing if it is larger than any amount can be. */
std::optional<CAmount> FromWord(const evmc::uint256be& w)
{
    for (int i = 0; i < 24; ++i) if (w.bytes[i]) return std::nullopt;
    uint64_t v = 0;
    for (int i = 24; i < 32; ++i) v = (v << 8) | w.bytes[i];
    if (v > uint64_t(MAX_MONEY)) return std::nullopt;
    return CAmount(v);
}

int64_t Words(size_t n) { return int64_t((n + 31) / 32); }

bool IsPrecompile(const address& a)
{
    if (a == MLDSA_VERIFY || a == WITHDRAW) return true;
    for (int i = 0; i < 19; ++i) if (a.bytes[i]) return false;
    return a.bytes[19] >= 0x01 && a.bytes[19] <= 0x11;
}

evmc::Result Fail(evmc_status_code s = EVMC_FAILURE) { return evmc::Result{s, 0, 0}; }

evmc::Result Done(int64_t gas_left, const uint8_t* out = nullptr, size_t size = 0)
{
    return evmc::Result{EVMC_SUCCESS, gas_left, 0, out, size};
}

class Host : public evmc::Host
{
public:
    Host(State& state, const Block& block, const Call& call) : m_state{state}, m_block{block}, m_call{call}, m_vm{evmc_create_evmone()} {}

    bool account_exists(const address& a) const noexcept override { return IsPrecompile(a) || m_state.Exists(a); }
    bytes32 get_storage(const address& a, const bytes32& key) const noexcept override { return m_state.Storage(a, key); }

    evmc_storage_status set_storage(const address& a, const bytes32& key, const bytes32& value) noexcept override
    {
        const bytes32 zero{};
        const auto current = m_state.Storage(a, key);
        const auto original = m_state.Original(a, key);
        m_state.SetStorage(a, key, value);
        if (current == value) return EVMC_STORAGE_ASSIGNED;
        if (original == current) {
            if (original == zero) return EVMC_STORAGE_ADDED;
            return value == zero ? EVMC_STORAGE_DELETED : EVMC_STORAGE_MODIFIED;
        }
        if (original != zero) {
            if (current == zero) return value == original ? EVMC_STORAGE_DELETED_RESTORED : EVMC_STORAGE_DELETED_ADDED;
            if (value == zero) return EVMC_STORAGE_MODIFIED_DELETED;
            if (value == original) return EVMC_STORAGE_MODIFIED_RESTORED;
            return EVMC_STORAGE_ASSIGNED;
        }
        return value == zero ? EVMC_STORAGE_ADDED_DELETED : EVMC_STORAGE_ASSIGNED;
    }

    evmc::uint256be get_balance(const address& a) const noexcept override { return ToWord(m_state.Balance(a)); }
    uint64_t get_nonce(const address& a) const noexcept override { return m_state.Nonce(a); }
    size_t get_code_size(const address& a) const noexcept override { return m_state.CodeOf(a).size(); }

    bytes32 get_code_hash(const address& a) const noexcept override
    {
        const auto* x = m_state.Find(a);
        return x ? x->code_hash : bytes32{};
    }

    size_t copy_code(const address& a, size_t offset, uint8_t* out, size_t size) const noexcept override
    {
        const auto& code = m_state.CodeOf(a);
        if (offset >= code.size()) return 0;
        const size_t n = std::min(size, code.size() - offset);
        std::memcpy(out, code.data() + offset, n);
        return n;
    }

    bool selfdestruct(const address& a, const address& to) noexcept override
    {
        // The balance moves to the address named. The contract is deleted when its call has
        // worked, if its storage is empty by then (CONTRACTS.md 3.5). Without a place for the
        // GEM to go (itself, or a closed address) nothing happens.
        if (a == to || m_state.Closed(to)) return false;
        const auto v = m_state.Balance(a);
        if (v > 0 && m_state.SubBalance(a, v)) m_state.AddBalance(to, v);
        m_state.AddDestruct(a);
        return true;
    }

    evmc::Result call(const evmc_message& msg) noexcept override
    {
        if (msg.depth > 1024) return Fail(EVMC_CALL_DEPTH_EXCEEDED);
        const auto value = FromWord(msg.value);
        if (!value) return Fail(EVMC_INSUFFICIENT_BALANCE);
        const auto snapshot = m_state.Snapshot();
        auto r = msg.kind == EVMC_CREATE || msg.kind == EVMC_CREATE2 ? Create(msg, *value) : Run(msg, *value);
        if (r.status_code != EVMC_SUCCESS) m_state.Revert(snapshot);
        return r;
    }

    evmc_tx_context get_tx_context() const noexcept override
    {
        evmc_tx_context c{};
        c.tx_gas_price = ToWord(m_call.gas_price);
        c.tx_origin = m_call.sender;
        c.block_number = m_block.height;
        c.block_timestamp = m_block.time;
        c.block_gas_limit = BLOCK_GAS_LIMIT;
        c.block_prev_randao = m_block.prev_hash;
        for (int i = 0; i < 8; ++i) c.chain_id.bytes[31 - i] = uint8_t(m_block.chain_id >> (8 * i));
        return c;
    }

    bytes32 get_block_hash(int64_t n) const noexcept override
    {
        if (!m_block.hash_of || n < 0 || n >= m_block.height || n < m_block.height - 256) return {};
        return m_block.hash_of(n);
    }

    void emit_log(const address& a, const uint8_t* data, size_t size, const bytes32 topics[], size_t count) noexcept override
    {
        m_state.AddLog({a, std::vector<uint8_t>(data, data + size), std::vector<bytes32>(topics, topics + count)});
    }

    evmc_access_status access_account(const address& a) noexcept override
    {
        if (IsPrecompile(a)) return EVMC_ACCESS_WARM;
        return m_state.Warm(a) ? EVMC_ACCESS_WARM : EVMC_ACCESS_COLD;
    }

    evmc_access_status access_storage(const address& a, const bytes32& key) noexcept override
    {
        return m_state.WarmSlot(a, key) ? EVMC_ACCESS_WARM : EVMC_ACCESS_COLD;
    }

    bytes32 get_transient_storage(const address& a, const bytes32& key) const noexcept override { return m_state.Transient(a, key); }
    void set_transient_storage(const address& a, const bytes32& key, const bytes32& value) noexcept override { m_state.SetTransient(a, key, value); }

private:
    bool Move(const address& from, const address& to, CAmount v)
    {
        if (v == 0) return true;
        if (!m_state.SubBalance(from, v)) return false;
        m_state.AddBalance(to, v);
        return true;
    }

    evmc::Result Create(const evmc_message& msg, CAmount value)
    {
        // The creator's nonce makes the address; the first call's nonce was already raised.
        if (msg.depth > 0) m_state.SetNonce(msg.sender, m_state.Nonce(msg.sender) + 1);
        const auto& a = msg.recipient;
        if (const auto* x = m_state.Find(a); x && (x->closed || x->nonce > 0 || !x->code.empty() || m_state.Slots().contains(a))) return Fail();
        m_state.Touch(a);
        m_state.SetNonce(a, 1);
        if (!Move(msg.sender, a, value)) return Fail(EVMC_INSUFFICIENT_BALANCE);
        evmc_message init = msg;
        init.input_data = nullptr;
        init.input_size = 0;
        auto r = m_vm.execute(*this, REVISION, init, msg.input_data, msg.input_size);
        if (r.status_code != EVMC_SUCCESS) return r;
        const size_t size = r.output_size;
        const int64_t cost = 200 * int64_t(size);
        if (size > MAX_CODE_SIZE || (size > 0 && r.output_data[0] == 0xEF) || cost > r.gas_left) return Fail();
        m_state.SetCode(a, Code(r.output_data, r.output_data + size));
        // evmone knows the new address itself (msg.recipient).
        return evmc::Result{EVMC_SUCCESS, r.gas_left - cost, r.gas_refund};
    }

    evmc::Result Run(const evmc_message& msg, CAmount value)
    {
        if (msg.code_address == WITHDRAW) return Withdraw(msg, value);
        // A closed address takes no GEM: they would be lost there.
        if (msg.kind == EVMC_CALL && value > 0 && m_state.Closed(msg.recipient)) return Fail();
        if (msg.kind == EVMC_CALL && !Move(msg.sender, msg.recipient, value)) return Fail(EVMC_INSUFFICIENT_BALANCE);
        if (IsPrecompile(msg.code_address)) return Precompile(msg);
        const auto& code = m_state.CodeOf(msg.code_address);
        if (code.empty()) return Done(msg.gas);
        return m_vm.execute(*this, REVISION, msg, code.data(), code.size());
    }

    evmc::Result Withdraw(const evmc_message& msg, CAmount value)
    {
        if (msg.kind != EVMC_CALL || msg.gas < WITHDRAW_GAS || msg.input_size != 33 || value < MIN_WITHDRAWAL) return Fail();
        const uint8_t version = msg.input_data[0];
        if (version != 2 && version != 3) return Fail();
        if (!m_state.SubBalance(msg.sender, value)) return Fail(EVMC_INSUFFICIENT_BALANCE);
        Withdrawal w{version, {}, value};
        std::memcpy(w.program.bytes, msg.input_data + 1, 32);
        m_state.AddWithdrawal(w);
        return Done(msg.gas - WITHDRAW_GAS);
    }

    evmc::Result Precompile(const evmc_message& msg)
    {
        const auto* in = msg.input_data;
        const size_t n = msg.input_size;
        int64_t cost;
        const auto& a = msg.code_address;
        if (a == ECRECOVER) cost = 3000;
        else if (a == SHA256) cost = 60 + 12 * Words(n);
        else if (a == RIPEMD160) cost = 600 + 120 * Words(n);
        else if (a == IDENTITY) cost = 15 + 3 * Words(n);
        else if (a == MLDSA_VERIFY) cost = MLDSA_VERIFY_GAS + 6 * Words(n);
        else return Fail(); // Ethereum's other built-in contracts are not part of Bitgem.
        if (cost > msg.gas) return Fail(EVMC_OUT_OF_GAS);
        const int64_t left = msg.gas - cost;

        // ecrecover checks ECDSA, which a quantum computer could forge: it never recovers a key.
        if (a == ECRECOVER) return Done(left);
        if (a == IDENTITY) return Done(left, in, n);
        uint8_t out[32]{};
        if (a == SHA256) {
            CSHA256().Write(in, n).Finalize(out);
        } else if (a == RIPEMD160) {
            CRIPEMD160().Write(in, n).Finalize(out + 12);
        } else {
            const size_t keys = mldsa44::PUBLIC_KEY_SIZE, sigs = mldsa44::SIGNATURE_SIZE;
            if (n >= keys + sigs && mldsa44::Verify({in + keys, sigs}, {in + keys + sigs, n - keys - sigs}, {in, keys})) out[31] = 1;
        }
        return Done(left, out, 32);
    }

    State& m_state;
    const Block& m_block;
    const Call& m_call;
    evmc::VM m_vm;
};

} // namespace

int64_t IntrinsicGas(const Call& call)
{
    int64_t gas = 21'000;
    for (const auto b : call.input) gas += b ? 16 : 4;
    if (call.to == address{}) gas += 32'000 + 2 * Words(call.input.size());
    return gas;
}

Receipt Execute(State& state, const Block& block, const Call& call)
{
    Receipt r;
    const bool create = call.to == address{};
    if (call.gas_limit <= 0 || call.gas_limit > BLOCK_GAS_LIMIT) { r.error = "gas limit out of range"; return r; }
    if (call.gas_price < 0 || !MoneyRange(call.gem_in) || !MoneyRange(call.value)) { r.error = "bad amount"; return r; }
    if (call.gas_price > 0 && call.gas_limit > MAX_MONEY / call.gas_price) { r.error = "gas fee too large"; return r; }
    if (create && call.input.size() > MAX_INITCODE_SIZE) { r.error = "contract code too large"; return r; }
    const int64_t intrinsic = IntrinsicGas(call);
    if (call.gas_limit < intrinsic) { r.error = "gas limit below the cost of the call"; return r; }

    state.BeginTransaction();
    const uint64_t bytes_before = state.Bytes();
    state.AddBalance(call.sender, call.gem_in);
    const uint64_t nonce = state.Nonce(call.sender);
    state.SetNonce(call.sender, nonce + 1);
    const auto to = create ? evmone::compute_create_address(call.sender, nonce) : call.to;
    state.Warm(call.sender);
    state.Warm(to);
    const auto ready = state.Snapshot();

    Host host{state, block, call};
    evmc_message msg{};
    msg.kind = create ? EVMC_CREATE : EVMC_CALL;
    msg.gas = call.gas_limit - intrinsic;
    msg.sender = call.sender;
    msg.recipient = to;
    msg.code_address = to;
    msg.value = ToWord(call.value);
    msg.input_data = call.input.data();
    msg.input_size = call.input.size();
    auto res = host.call(msg);

    r.status = res.status_code;
    int64_t used = call.gas_limit - (res.status_code == EVMC_SUCCESS || res.status_code == EVMC_REVERT ? res.gas_left : 0);
    if (res.status_code == EVMC_SUCCESS) {
        // Contracts that asked to be deleted and have nothing left go now.
        for (const auto& a : std::vector<address>{state.Destructs()}) {
            if (const auto* x = state.Find(a); x && !x->closed && x->balance == 0 && !state.HasStorage(a)) state.Close(a);
        }
        used -= std::min<int64_t>(res.gas_refund, used / 5);
        r.outcome = Outcome::SUCCESS;
        if (create) r.created = to;
    } else {
        r.outcome = Outcome::FAILED;
    }
    r.output.assign(res.output_data, res.output_data + res.output_size);

    // Storage deposit: the caller pays for what the state grew, and gets back what it shrank.
    auto settle = [&] {
        const CAmount change = (CAmount(state.Bytes()) - CAmount(bytes_before)) * DEPOSIT_PER_BYTE;
        if (change > 0 && !state.SubBalance(call.sender, change)) return false;
        if (change < 0) state.AddBalance(call.sender, -change);
        state.AddDeposits(change);
        r.deposit = change;
        return true;
    };
    if (!settle()) {
        state.Revert(ready);
        r.outcome = Outcome::NO_DEPOSIT;
        r.output.clear();
        r.created = {};
        if (!settle()) {
            // Not even the caller's new account can be paid for: no block may hold this call.
            state.Revert(0);
            r = {};
            r.error = "the value does not cover the deposit of a new account";
            return r;
        }
    }

    r.valid = true;
    r.gas_used = used;
    r.gas_refund = (call.gas_limit - used) * call.gas_price;
    if (r.gas_refund > 0) state.AddBalance(call.sender, r.gas_refund);
    r.logs = state.Logs();
    r.withdrawals = state.Withdrawals();
    return r;
}

} // namespace gemevm
