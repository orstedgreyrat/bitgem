// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_EVM_CALLS_H
#define BITGEM_EVM_CALLS_H

#include <bitgem/evm/executor.h>
#include <bitgem/finality/finality.h>
#include <primitives/transaction.h>
#include <script/script.h>

#include <functional>
#include <optional>
#include <string>
#include <vector>

/**
 * Contract calls inside GEM transactions (docs/CONTRACTS.md 3.2).
 *
 *  - A call output is `OP_4 <20-byte address>`. Its GEM leave the UTXO set (the output is
 *    unspendable, see CScript::IsUnspendable) and arrive in the caller's account. The zero
 *    address makes a new contract from the input bytes.
 *  - A transaction has at most one call output. Its first input must spend a witness
 *    version 2 output (an ML-DSA-44 key hash) with three witness items: the signature, the
 *    public key, and the call: gas limit, gas price and value (8 bytes each, little endian)
 *    and the input bytes (with their length in front, as everywhere in GEM transactions).
 *    The signature covers the call, as a Taproot signature covers its annex.
 *  - The caller is the first 20 bytes of the SHA256 of that public key.
 *  - The transaction fee must cover the gas limit times the gas price. What the call does
 *    not use goes back to the caller's account; the rest is the miner's.
 *  - GEM leave the account state through the withdraw contract. The miner pays them in the
 *    settlement transaction, the second of the block; see BuildSettlement.
 */
namespace gemevm {

inline bool IsCallOutput(const CScript& s) { return s.size() == 22 && s[0] == OP_4 && s[1] == 20; }

/** The prevout of the one input of a settlement transaction. */
inline constexpr uint32_t SETTLEMENT_INDEX{0xfffffffe};

inline bool IsSettlement(const CTransaction& tx)
{
    return tx.vin.size() == 1 && tx.vin[0].prevout.hash.IsNull() && tx.vin[0].prevout.n == SETTLEMENT_INDEX;
}

/** Adds payments to ML-DSA key hashes and vaults: the daily rewards of validators (docs/FINALITY.md 12) follow the withdrawals. */
void AddPayouts(std::vector<Withdrawal>& withdrawals, const std::vector<std::pair<gemfinal::Owner, CAmount>>& payouts);
/** The settlement transaction that pays these withdrawals in the block at this height. */
CTransactionRef BuildSettlement(int height, const std::vector<Withdrawal>& withdrawals);

/** The call item of a witness: gas limit, gas price, value, input. */
std::vector<unsigned char> CallItem(int64_t gas_limit, CAmount gas_price, CAmount value, const std::vector<uint8_t>& input);

/** The contract address of an ML-DSA-44 public key: the first 20 bytes of its SHA256. */
address AccountOf(std::span<const unsigned char> public_key);

/**
 * The call of a transaction, or nothing. `spent(i)` gives the script of the output that input i
 * spends. If the transaction breaks a rule of calls, `error` says which, and nothing is returned.
 */
std::optional<Call> ParseCall(const CTransaction& tx, const std::function<const CScript&(size_t)>& spent, std::string& error);

} // namespace gemevm

#endif // BITGEM_EVM_CALLS_H
