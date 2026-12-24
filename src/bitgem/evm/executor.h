// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_EVM_EXECUTOR_H
#define BITGEM_EVM_EXECUTOR_H

#include <bitgem/evm/state.h>

#include <functional>
#include <string>

/**
 * Runs one contract call of a GEM transaction (docs/CONTRACTS.md, sections 3 to 5).
 *
 * The GEM of the version 4 output first arrive in the caller's account; the
 * call then sends its value from that account, which may be more or less than
 * what arrived. If the call fails, everything stays with the caller. Unused gas comes back to the caller's account, and the storage
 * deposit is taken from it, or given back to it, at the end.
 */
namespace gemevm {

using evmc::literals::operator""_address;

/** Contracts as Ethereum's Prague, with the changes of section 4. */
inline constexpr evmc_revision REVISION{EVMC_PRAGUE};
inline constexpr int64_t BLOCK_GAS_LIMIT{150'000'000};
/** Ors per gas that every call pays at least, so that filling blocks with work is never free. */
inline constexpr CAmount MIN_GAS_PRICE{1};
inline constexpr size_t MAX_CODE_SIZE{24'576};
inline constexpr size_t MAX_INITCODE_SIZE{2 * MAX_CODE_SIZE};
/** Smallest withdrawal to a GEM output, so that none is dust. */
inline constexpr CAmount MIN_WITHDRAWAL{1'000};

// Built-in contracts at fixed addresses (section 4).
inline constexpr auto ECRECOVER = 0x0000000000000000000000000000000000000001_address;
inline constexpr auto SHA256 = 0x0000000000000000000000000000000000000002_address;
inline constexpr auto RIPEMD160 = 0x0000000000000000000000000000000000000003_address;
inline constexpr auto IDENTITY = 0x0000000000000000000000000000000000000004_address;
/** mldsaVerify(public key 1,312 bytes || signature 2,420 bytes || message): 32 bytes, 1 if valid. */
inline constexpr auto MLDSA_VERIFY = 0x0000000000000000000000000000000000000d5a_address;
/** Send the call's value to a GEM output: input = witness version (1 byte) || program (32 bytes). */
inline constexpr auto WITHDRAW = 0x0000000000000000000000000000000000000d5b_address;

inline constexpr int64_t MLDSA_VERIFY_GAS{30'000};
inline constexpr int64_t WITHDRAW_GAS{20'000};

struct Block {
    int64_t height{0};
    int64_t time{0};
    uint64_t chain_id{0};
    bytes32 prev_hash{};
    /** Hash of an earlier block, for BLOCKHASH. Empty: unknown. */
    std::function<bytes32(int64_t)> hash_of;
};

struct Call {
    address sender{};
    /** Zero: make a new contract from the input. */
    address to{};
    /** GEM of the version 4 output, in ors: they arrive in the caller's account first. */
    CAmount gem_in{0};
    /** What the call sends (Ethereum's msg.value), from the caller's account. */
    CAmount value{0};
    int64_t gas_limit{0};
    /** Ors per gas. */
    CAmount gas_price{0};
    std::vector<uint8_t> input;
};

enum class Outcome {
    SUCCESS,
    /** The contract failed or reverted. Its changes are undone, its gas is spent. */
    FAILED,
    /** The call worked but the caller could not pay the storage deposit. Undone. */
    NO_DEPOSIT,
};

struct Receipt {
    /** False: the transaction itself is invalid and cannot be in a block. */
    bool valid{false};
    std::string error;
    Outcome outcome{Outcome::FAILED};
    evmc_status_code status{EVMC_FAILURE};
    int64_t gas_used{0};
    /** Gas the caller paid for and did not use, given back in ors. */
    CAmount gas_refund{0};
    /** Storage deposit taken (positive) or given back (negative). */
    CAmount deposit{0};
    address created{};
    std::vector<uint8_t> output;
    std::vector<Log> logs;
    std::vector<Withdrawal> withdrawals;
};

/** Gas a call costs before it runs (Ethereum's intrinsic gas). */
int64_t IntrinsicGas(const Call& call);

Receipt Execute(State& state, const Block& block, const Call& call);

} // namespace gemevm

#endif // BITGEM_EVM_EXECUTOR_H
