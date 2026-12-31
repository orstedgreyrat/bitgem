// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_FINALITY_CHAIN_H
#define BITGEM_FINALITY_CHAIN_H

#include <bitgem/finality/finality.h>
#include <primitives/block.h>
#include <primitives/transaction.h>
#include <script/script.h>

#include <functional>
#include <optional>
#include <span>
#include <vector>

/**
 * How stake and seals are written in blocks (docs/FINALITY.md section 11).
 *
 * A ticket or a bond is an output of witness version 3 whose script is
 *     <end> OP_CHECKLOCKTIMEVERIFY OP_DROP OP_DUP OP_SHA256 <owner> OP_EQUALVERIFY OP_CHECKSIG
 * so it can only be spent by its owner, and not before the height `end`. When
 * the owner is a vault it is an output of witness version 6 instead, the SHA256
 * of `end` (4 bytes) and the vault's hash, which only both signatures of the
 * vault can spend, and not before `end` either (docs/VAULT.md section 4). The
 * same transaction says what it is in an OP_RETURN output that starts with
 * "GEMS" and a kind byte. Seals and proofs of double seals are OP_RETURN
 * outputs of ordinary transactions, so they travel and are mined like any
 * transaction. Records that do not follow the rules are ignored; they never
 * make a transaction or a block invalid.
 *
 * An open bond has the height 0 in its script, so the script alone would let
 * the owner spend it at any time. The ledger keeps its lock instead: a block
 * that spends it without an order to redeem, or sooner than RELEASE_BLOCKS
 * after that order, is invalid (MaySpend below). The one exception is a
 * transaction that puts the bond and more GEM into a new bond (Kind::BOND_ADD).
 */
namespace gemfinal {

enum class Kind : uint8_t { TICKET = 1, BOND = 2, DELEGATE = 3, SEAL = 4, DOUBLE_SEAL = 5, NAME = 6, OPEN_BOND = 7, BOND_ORDER = 8, BOND_ADD = 9 };

/** What the owner of an open bond can order. */
enum class BondOrder : uint8_t { STOP_RENEWING = 0, RENEW = 1, REDEEM = 2 };

/** What a witness that spends a ticket or bond shows last: its script, or for a vault `end` as 4 bytes. */
CScript LockScript(int end, const Owner& owner);
/** The output of a ticket or bond: witness version 3 and the SHA256 of the script, or version 6 for a vault. */
CScript LockOutput(int end, const Owner& owner);
/** Id of an output in the ledger. */
Id OutputId(const COutPoint& out);

/** An OP_RETURN output carrying a record (the tag is added). */
CScript RecordOutput(std::span<const unsigned char> record);
/** The record of an output, without the tag, if it carries one. */
std::optional<std::vector<unsigned char>> ReadRecord(const CScript& script);

std::vector<unsigned char> TicketRecord(uint8_t vout, Lock lock, const Id& validator, int end, const Owner& owner);
/** `signature` by the validator key over BondMessage(owner, commission_bp, end). */
std::vector<unsigned char> BondRecord(uint8_t vout, int commission_bp, int end, const uint256& owner,
                                      std::span<const unsigned char> validator_key, std::span<const unsigned char> signature);
/** `signature` by the validator key over OpenBondMessage(owner, payee, commission_bp, period, renew). The output is LockOutput(0, owner). */
std::vector<unsigned char> OpenBondRecord(uint8_t vout, int commission_bp, uint8_t period, bool renew, const Owner& owner, const Owner& payee,
                                          std::span<const unsigned char> validator_key, std::span<const unsigned char> signature);
/** Valid when the same transaction spends a plain output of the bond's owner. */
std::vector<unsigned char> BondOrderRecord(const Id& validator, BondOrder order);
/** Valid when the same transaction spends the validator's bond, and output `vout` is LockOutput(0, owner) with at least 100 GEM more. */
std::vector<unsigned char> BondAddRecord(uint8_t vout, const Id& validator);
/** Valid when the same transaction spends a plain output of the ticket's owner. */
std::vector<unsigned char> DelegateRecord(const COutPoint& ticket, const Id& validator);
std::vector<unsigned char> SealRecord(int height, const uint256& block_hash, std::span<const unsigned char> validator_key,
                                      std::span<const unsigned char> signature);
std::vector<unsigned char> DoubleSealRecord(int height, std::span<const unsigned char> validator_key, const uint256& hash_a,
                                            std::span<const unsigned char> sig_a, const uint256& hash_b, std::span<const unsigned char> sig_b);

/** A validly-signed seal found in a block: the checkpoint it vouches (height + block) and the validator. */
struct SealInfo {
    int height;
    uint256 block_hash;
    std::vector<unsigned char> validator_key;
};
/** Every seal in `block` whose signature verifies, for any checkpoint height. Reads block bodies only (no
 *  ledger state), so a competing branch can be judged before it is ever connected. The signature checks are
 *  post-quantum and costly, so a caller that scans the same block repeatedly should cache the result; a
 *  block's bytes never change, so the verified seals never change either. Filter by `height` to pick a
 *  single checkpoint. */
std::vector<SealInfo> SealsIn(const CBlock& block);

/** `signature` by the validator key over NameMessage(count, name). Nodes that do not know it ignore it. */
std::vector<unsigned char> NameRecord(uint32_t count, std::string_view name, std::span<const unsigned char> validator_key,
                                      std::span<const unsigned char> signature);

/** A transaction that adds GEM to a bond. */
struct BondAdd {
    Id validator;
    Id from;        //!< the bond's output now, which the transaction spends
    uint32_t vout;  //!< its new output
};
/** What a transaction adds to a bond, if it follows the rules. It may do so for one bond only. */
std::optional<BondAdd> FindBondAdd(const Ledger& ledger, const CTransaction& tx);
/** Whether a transaction in a block at this height may spend its inputs, as far as bonds are concerned. */
bool MaySpend(const Ledger& ledger, const CTransaction& tx, int height);
/** The reward that a transaction would release now. A bond that only grows releases nothing. */
CAmount RewardOf(const Ledger& ledger, const CTransaction& tx);

/** Hash of this chain's block at a height below the block being added. */
using HashAt = std::function<uint256(int)>;

/**
 * Steps for one block, in this order: BeginBlock (the daily payouts, which the
 * block's settlement makes; see Ledger::Payouts; then seals and proofs, then the
 * checkpoint 12 blocks back is closed when the height is a checkpoint),
 * ApplyTx for every transaction but the coinbase, EndBlock (the new
 * checkpoint is prepared).
 *
 * `reward` is what the miners left for the closed checkpoint, `mined` the GEM
 * mined up to this block.
 */
void BeginBlock(Ledger& ledger, const CBlock& block, int height, const HashAt& hash_at, CAmount reward, CAmount mined);
/** Releases spent tickets and bonds and returns their reward, then reads the records. `spent` are the coins the inputs spend. */
CAmount ApplyTx(Ledger& ledger, const CTransaction& tx, std::span<const CTxOut> spent, int height);
void EndBlock(Ledger& ledger, int height);

} // namespace gemfinal

#endif // BITGEM_FINALITY_CHAIN_H
