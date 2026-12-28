// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Commands for staking (docs/FINALITY.md): what wallets need to show
// tickets and validators, and the outputs that make a ticket.

#include <rpc/register.h> // IWYU pragma: associated

#include <addresstype.h>
#include <bitgem/finality/chain.h>
#include <bitgem/finality/finality.h>
#include <bitgem/crypto/mldsa.h>
#include <random.h>
#include <support/cleanse.h>
#include <chain.h>
#include <consensus/amount.h>
#include <core_io.h>
#include <key_io.h>
#include <rpc/server.h>
#include <rpc/server_util.h>
#include <rpc/util.h>
#include <univalue.h>
#include <util/strencodings.h>
#include <validation.h>
#include <node/blockstorage.h>
#include <primitives/block.h>

#include <algorithm>
#include <map>
#include <optional>
#include <string>
#include <vector>

namespace {

constexpr const char* LOCK_NAMES[]{"7d", "30d", "3m", "6m"};

/** The owner behind an address: gem1z..., or gem2z... for a vault. */
gemfinal::Owner OwnerOf(const UniValue& value)
{
    const CTxDestination dest{DecodeDestination(value.get_str())};
    const auto* w = std::get_if<WitnessUnknown>(&dest);
    if (!w || (w->GetWitnessVersion() != 2 && w->GetWitnessVersion() != 5) || w->GetWitnessProgram().size() != 32) {
        throw JSONRPCError(RPC_INVALID_ADDRESS_OR_KEY, "The owner must be a quantum-resistant address (gem1z... or gem2z...)");
    }
    return {uint256{w->GetWitnessProgram()}, w->GetWitnessVersion() == 5};
}

std::string AddressOf(const gemfinal::Owner& owner)
{
    return EncodeDestination(WitnessUnknown{static_cast<unsigned int>(owner.WitnessVersion()), std::vector<unsigned char>(owner.key.begin(), owner.key.end())});
}

/** Before the vault rules begin, GEM locked for a vault would have no lock at all. */
void CheckVaults(const ChainstateManager& chainman, const gemfinal::Owner& a, const gemfinal::Owner& b = {}) EXCLUSIVE_LOCKS_REQUIRED(::cs_main)
{
    if ((a.vault || b.vault) && chainman.ActiveChain().Height() + 1 < chainman.GetConsensus().nVaultHeight) {
        throw JSONRPCError(RPC_INVALID_PARAMETER, "Vault addresses do not work on this network yet");
    }
}

gemfinal::Id ParseId(const UniValue& value, const std::string& name)
{
    const auto id = uint256::FromHex(value.get_str());
    if (!id) throw JSONRPCError(RPC_INVALID_PARAMETER, name + " must be 64 hex digits");
    return *id;
}

gemfinal::Lock ParseLock(const UniValue& value)
{
    for (size_t i = 0; i < std::size(LOCK_NAMES); ++i) {
        if (value.get_str() == LOCK_NAMES[i]) return static_cast<gemfinal::Lock>(i);
    }
    throw JSONRPCError(RPC_INVALID_PARAMETER, "lock must be 7d, 30d, 3m or 6m");
}

/** The ledger after the tip; an empty one before the first block. */
gemfinal::Ledger TipLedger(const ChainstateManager& chainman) EXCLUSIVE_LOCKS_REQUIRED(::cs_main)
{
    if (auto l = FinalityLedgerAtTip()) return *l;
    gemfinal::Ledger empty;
    empty.SetStartTickets(chainman.GetConsensus().nFinalityStartTickets);
    empty.SetOpenBondHeight(chainman.GetConsensus().nOpenBondHeight);
    empty.SetVaultHeight(chainman.GetConsensus().nVaultHeight);
    return empty;
}

/** A validator key from its seed; the secret key is wiped when it goes. */
struct ValidatorKey {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> sec;
    explicit ValidatorKey(const UniValue& value)
    {
        auto seed = TryParseHex<unsigned char>(value.get_str());
        if (!seed || seed->size() != mldsa44::SEED_SIZE) throw JSONRPCError(RPC_INVALID_PARAMETER, "The validator seed must be 32 bytes (64 hex digits)");
        const bool ok = mldsa44::KeyPairFromSeed(std::span<const unsigned char, mldsa44::SEED_SIZE>{seed->data(), mldsa44::SEED_SIZE}, pub, sec);
        memory_cleanse(seed->data(), seed->size());
        if (!ok) throw JSONRPCError(RPC_INTERNAL_ERROR, "ML-DSA key generation failed");
    }
    ~ValidatorKey() { memory_cleanse(sec.data(), sec.size()); }
    std::vector<unsigned char> Sign(std::span<const unsigned char> message) const
    {
        std::vector<unsigned char> sig(mldsa44::SIGNATURE_SIZE);
        std::array<unsigned char, mldsa44::RANDOM_SIZE> rnd;
        GetStrongRandBytes(rnd);
        if (!mldsa44::Sign(std::span<unsigned char, mldsa44::SIGNATURE_SIZE>{sig.data(), sig.size()}, message, sec, rnd)) throw JSONRPCError(RPC_INTERNAL_ERROR, "ML-DSA signing failed");
        return sig;
    }
};

} // namespace

static RPCMethod getstakeinfo()
{
    return RPCMethod{
        "getstakeinfo",
        "The state of staking at the chain tip: GEM locked in tickets, whether final blocks have started,\n"
        "what is still missing for the start, and the newest final block.\n",
        {},
        RPCResult{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::NUM, "height", "The tip"},
            {RPCResult::Type::BOOL, "started", "Whether checkpoints can become final"},
            {RPCResult::Type::NUM, "tickets", "Tickets that count now"},
            {RPCResult::Type::NUM, "waiting", "Tickets in their first day, which do not count yet"},
            {RPCResult::Type::NUM, "starttickets", "Tickets needed to start"},
            {RPCResult::Type::STR_AMOUNT, "locked", "GEM in counting tickets and active bonds"},
            {RPCResult::Type::STR_AMOUNT, "startlocked", "GEM that must be locked to start (5% of the mined GEM)"},
            {RPCResult::Type::NUM, "validators", "Validators that can be chosen"},
            {RPCResult::Type::NUM, "active", "Validators that sign the next checkpoint"},
            {RPCResult::Type::NUM, "ticketprice", "GEM per ticket"},
            {RPCResult::Type::STR_AMOUNT, "blockreward", "New GEM of the next block"},
            {RPCResult::Type::STR_AMOUNT, "minerreward", "The miner's part of it, without the fees; the rest is for validators and tickets"},
            {RPCResult::Type::OBJ, "lastfinal", /*optional=*/true, "The newest final checkpoint", {
                {RPCResult::Type::NUM, "height", ""},
                {RPCResult::Type::STR_HEX, "hash", ""},
            }},
        }},
        RPCExamples{HelpExampleCli("getstakeinfo", "")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const int height{chainman.ActiveChain().Height()};
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            CAmount locked{0};
            int64_t counting{0}, waiting{0};
            for (const auto& [id, t] : ledger.Tickets()) {
                if (t.released) continue;
                if (t.counting) {
                    counting += t.amount / gemfinal::TICKET_PRICE;
                    locked += t.amount;
                } else if (height < t.end) {
                    waiting += t.amount / gemfinal::TICKET_PRICE;
                }
            }
            for (const gemfinal::Id& id : ledger.Active()) locked += ledger.GetValidator(id)->bond;
            int64_t validators{0};
            for (const auto& [id, v] : ledger.Validators()) validators += !v.removed && !v.released;
            const CAmount mined{GetMinedSupply(std::max(height, 0), chainman.GetConsensus())};
            UniValue r(UniValue::VOBJ);
            r.pushKV("height", height);
            r.pushKV("started", ledger.Started(mined));
            r.pushKV("tickets", counting);
            r.pushKV("waiting", waiting);
            r.pushKV("starttickets", chainman.GetConsensus().nFinalityStartTickets);
            r.pushKV("locked", ValueFromAmount(locked));
            r.pushKV("startlocked", ValueFromAmount((mined / 10000) * gemfinal::START_SHARE_BP));
            r.pushKV("validators", validators);
            r.pushKV("active", uint64_t(ledger.Active().size()));
            r.pushKV("ticketprice", gemfinal::TICKET_PRICE / COIN);
            r.pushKV("blockreward", ValueFromAmount(GetBlockSubsidy(height + 1, chainman.GetConsensus())));
            r.pushKV("minerreward", ValueFromAmount(GetMinerSubsidy(height + 1, chainman.GetConsensus())));
            if (auto last = ledger.LastFinal()) {
                UniValue f(UniValue::VOBJ);
                f.pushKV("height", last->first);
                f.pushKV("hash", last->second.GetHex());
                r.pushKV("lastfinal", f);
            }
            return r;
        },
    };
}

static RPCMethod listvalidators()
{
    return RPCMethod{
        "listvalidators",
        "The validators that tickets can be delegated to, the most supported first.\n",
        {},
        RPCResult{RPCResult::Type::ARR, "", "", {{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR_HEX, "id", "SHA256 of the validator's key; tickets name it"},
            {RPCResult::Type::STR_AMOUNT, "bond", "The validator's own GEM"},
            {RPCResult::Type::NUM, "commission", "Share of its delegators' reward it keeps, in percent"},
            {RPCResult::Type::NUM, "weight", "Own bond and delegated tickets, with their lock weights, in tenths of a ticket"},
            {RPCResult::Type::NUM, "share", "Part of all support, in percent"},
            {RPCResult::Type::BOOL, "active", "Signs the next checkpoint"},
            {RPCResult::Type::BOOL, "full", "At the 5% cap: more tickets add no weight"},
            {RPCResult::Type::NUM, "signed", "Checkpoints it signed"},
            {RPCResult::Type::NUM, "missed", "Checkpoints it should have signed and did not"},
            {RPCResult::Type::NUM, "end", "Height from which its bond can be spent"},
            {RPCResult::Type::STR, "name", "The name it chose, empty for none"},
        }}}},
        RPCExamples{HelpExampleCli("listvalidators", "")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            std::vector<const gemfinal::Validator*> list;
            int64_t total{0};
            for (const auto& [id, v] : ledger.Validators()) {
                if (v.removed || v.released) continue;
                list.push_back(&v);
                total += gemfinal::Ledger::BondWeight(v) + v.delegated;
            }
            auto weight = [](const gemfinal::Validator* v) { return gemfinal::Ledger::BondWeight(*v) + v->delegated; };
            std::sort(list.begin(), list.end(), [&](auto a, auto b) { return weight(a) > weight(b); });
            const auto& active{ledger.Active()};
            UniValue r(UniValue::VARR);
            for (const gemfinal::Validator* v : list) {
                UniValue o(UniValue::VOBJ);
                o.pushKV("id", v->id.GetHex());
                o.pushKV("bond", ValueFromAmount(v->bond));
                o.pushKV("commission", v->commission_bp / 100.0);
                o.pushKV("weight", weight(v));
                o.pushKV("share", total > 0 ? weight(v) * 100.0 / total : 0.0);
                o.pushKV("active", std::find(active.begin(), active.end(), v->id) != active.end());
                // With fewer than 20 validators some must be over 5%: then none is full, or nobody could stake at all.
                o.pushKV("full", list.size() * gemfinal::CAP_BP >= 10000 && ledger.WouldPassCap(v->id, 10));
                o.pushKV("signed", v->signed_count);
                o.pushKV("missed", v->missed_count);
                o.pushKV("end", v->end);
                o.pushKV("name", ledger.NameOf(v->id));
                r.push_back(o);
            }
            return r;
        },
    };
}

static RPCMethod getvalidator()
{
    return RPCMethod{
        "getvalidator",
        "One validator, also one that was removed: its bond, reward and tickets. An empty object when there is none.\n",
        {{"id", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator's id"}},
        RPCResult{RPCResult::Type::ANY, "", "The validator"},
        RPCExamples{HelpExampleCli("getvalidator", "\"<validator id>\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemfinal::Id id{ParseId(request.params[0], "id")};
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            UniValue o(UniValue::VOBJ);
            const gemfinal::Validator* v{ledger.GetValidator(id)};
            if (!v || v->released) return o;
            CAmount delegated{0};
            for (const auto& [tid, t] : ledger.Tickets()) if (!t.released && t.validator == id) delegated += t.amount;
            const auto& active{ledger.Active()};
            const int script_end{v->open ? 0 : v->end};
            const CScript lock{gemfinal::LockOutput(script_end, v->owner)};
            o.pushKV("id", id.GetHex());
            o.pushKV("name", ledger.NameOf(id));
            o.pushKV("owner", AddressOf(v->owner));
            o.pushKV("rewardaddress", AddressOf(v->open ? v->payee : v->owner));
            o.pushKV("bond", ValueFromAmount(v->bond));
            o.pushKV("bondweight", gemfinal::Ledger::BondWeight(*v));
            o.pushKV("weight", gemfinal::Ledger::BondWeight(*v) + v->delegated);
            o.pushKV("added", ValueFromAmount(v->added)); // part of the bond that does not count yet
            if (v->added > 0) o.pushKV("addedcounts", (v->added_at + gemfinal::WAIT_BLOCKS + gemfinal::CHECKPOINT_INTERVAL - 1) / gemfinal::CHECKPOINT_INTERVAL * gemfinal::CHECKPOINT_INTERVAL);
            o.pushKV("commission", v->commission_bp / 100.0);
            o.pushKV("reward", ValueFromAmount(v->earned));
            o.pushKV("paid", ValueFromAmount(v->paid)); // to rewardaddress, once a day
            // What the next payout holds: what is free now, and the day that becomes free with it.
            const CAmount next{v->open && !v->removed ? v->Payable() : 0};
            o.pushKV("nextpayout", ValueFromAmount(next >= gemfinal::MIN_PAYOUT ? next : 0));
            o.pushKV("nextpayoutheight", (chainman.ActiveChain().Height() / gemfinal::PAYOUT_BLOCKS + 1) * gemfinal::PAYOUT_BLOCKS);
            o.pushKV("tickets", delegated / gemfinal::TICKET_PRICE);
            o.pushKV("ticketgem", ValueFromAmount(delegated));
            o.pushKV("active", std::find(active.begin(), active.end(), id) != active.end());
            o.pushKV("removed", v->removed);
            o.pushKV("signed", v->signed_count);
            o.pushKV("missed", v->missed_count);
            o.pushKV("height", v->height);
            o.pushKV("end", v->end);
            o.pushKV("open", v->open);
            o.pushKV("days", v->open ? gemfinal::BOND_DAYS[v->period] : 0);
            o.pushKV("renew", v->renew);
            o.pushKV("renewuntil", v->end - gemfinal::RELEASE_BLOCKS); // last block in which renewing can be stopped
            o.pushKV("mined", v->mined);
            o.pushKV("mineduntil", v->mined > 0 ? v->mined + gemfinal::MINING_BLOCKS : 0);
            o.pushKV("exit", v->exit);
            o.pushKV("penalty", ValueFromAmount(v->penalty));
            if (const auto from{v->SpendFrom()}) {
                o.pushKV("spendfrom", *from);
                if (!v->open) o.pushKV("sealsuntil", v->end - gemfinal::RELEASE_BLOCKS);
            }
            if (auto last = ledger.LastFinal()) o.pushKV("lastfinal", last->first);
            o.pushKV("script", HexStr(gemfinal::LockScript(script_end, v->owner)));
            // The ledger names the bond by its output id: find the output in its block.
            CBlock block;
            const CBlockIndex* index{chainman.ActiveChain()[v->added_at > 0 ? v->added_at : v->height]};
            if (index && chainman.m_blockman.ReadBlock(block, *index)) {
                for (const auto& tx : block.vtx) {
                    for (uint32_t n = 0; n < tx->vout.size(); ++n) {
                        if (tx->vout[n].scriptPubKey != lock || gemfinal::OutputId(COutPoint{tx->GetHash(), n}) != v->bond_output) continue;
                        o.pushKV("txid", tx->GetHash().GetHex());
                        o.pushKV("vout", n);
                    }
                }
            }
            return o;
        },
    };
}

static RPCMethod makename()
{
    return RPCMethod{
        "makename",
        "The record that gives a validator its name, as the output script to put in a transaction (OP_RETURN, 0 GEM).\n"
        "Wallets show it next to the validator. One name belongs to one validator. An empty name takes it away.\n",
        {
            {"seed", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator key's 32-byte seed"},
            {"name", RPCArg::Type::STR, RPCArg::Optional::NO, "1 to 24 letters, digits, single spaces and dashes"},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {{RPCResult::Type::STR_HEX, "record", "Output script of the record"}}},
        RPCExamples{HelpExampleCli("makename", "\"<seed>\" \"Emerald Node\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const ValidatorKey key{request.params[0]};
            const std::string name{request.params[1].get_str()};
            if (!gemfinal::IsValidName(name)) throw JSONRPCError(RPC_INVALID_PARAMETER, "A name has 1 to 24 letters, digits, single spaces and dashes");
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            const gemfinal::Id id{gemfinal::KeyHash(key.pub)};
            if (ledger.NameTaken(id, name)) throw JSONRPCError(RPC_INVALID_PARAMETER, "Another validator already has this name");
            const uint32_t count{ledger.NextNameCount(id)};
            const auto sig{key.Sign(gemfinal::NameMessage(count, name))};
            UniValue r(UniValue::VOBJ);
            r.pushKV("record", HexStr(gemfinal::RecordOutput(gemfinal::NameRecord(count, name, key.pub, sig))));
            return r;
        },
    };
}

static RPCMethod listtickets()
{
    return RPCMethod{
        "listtickets",
        "The tickets of one owner, with the reward each has earned so far.\n",
        {{"owner", RPCArg::Type::STR, RPCArg::Optional::NO, "The owner's address (gem1z... or gem2z...)"}},
        RPCResult{RPCResult::Type::ARR, "", "", {{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR_HEX, "id", "The ticket"},
            {RPCResult::Type::STR_AMOUNT, "amount", "GEM locked"},
            {RPCResult::Type::NUM, "tickets", "Tickets of 100 GEM"},
            {RPCResult::Type::STR, "lock", "7d, 30d, 3m or 6m"},
            {RPCResult::Type::NUM, "height", "Block that holds it"},
            {RPCResult::Type::NUM, "end", "Height from which it can be spent"},
            {RPCResult::Type::STR_HEX, "validator", "Delegated to"},
            {RPCResult::Type::BOOL, "counting", "Counts for its validator now"},
            {RPCResult::Type::STR_AMOUNT, "reward", "Earned so far, paid when it is spent after its end"},
            {RPCResult::Type::STR_HEX, "txid", /*optional=*/true, "Transaction that holds the locked GEM"},
            {RPCResult::Type::NUM, "vout", /*optional=*/true, "Its place among the outputs"},
            {RPCResult::Type::STR_HEX, "script", "The script behind the lock, which spending it shows; for a vault the 4 bytes of \"end\""},
        }}}},
        RPCExamples{HelpExampleCli("listtickets", "\"gem1z...\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemfinal::Owner owner{OwnerOf(request.params[0])};
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            UniValue r(UniValue::VARR);
            std::map<int, CBlock> blocks; // the ledger names a ticket by its output id: find the output in its block
            for (const auto& [id, t] : ledger.Tickets()) {
                if (!(t.owner == owner) || t.released) continue;
                const CScript lock{gemfinal::LockOutput(t.end, t.owner)};
                std::optional<COutPoint> where;
                if (const CBlockIndex* index{chainman.ActiveChain()[t.height]}) {
                    auto b = blocks.find(t.height);
                    if (b == blocks.end()) {
                        CBlock block;
                        if (chainman.m_blockman.ReadBlock(block, *index)) b = blocks.emplace(t.height, std::move(block)).first;
                    }
                    if (b != blocks.end()) {
                        for (const auto& tx : b->second.vtx) {
                            for (uint32_t n = 0; n < tx->vout.size() && !where; ++n) {
                                if (tx->vout[n].scriptPubKey == lock && gemfinal::OutputId(COutPoint{tx->GetHash(), n}) == id) where = COutPoint{tx->GetHash(), n};
                            }
                            if (where) break;
                        }
                    }
                }
                UniValue o(UniValue::VOBJ);
                o.pushKV("id", id.GetHex());
                o.pushKV("amount", ValueFromAmount(t.amount));
                o.pushKV("tickets", t.amount / gemfinal::TICKET_PRICE);
                o.pushKV("lock", LOCK_NAMES[static_cast<int>(t.lock)]);
                o.pushKV("height", t.height);
                o.pushKV("end", t.end);
                o.pushKV("validator", t.validator.GetHex());
                o.pushKV("counting", t.counting);
                o.pushKV("reward", ValueFromAmount(ledger.TicketReward(id)));
                if (where) {
                    o.pushKV("txid", where->hash.GetHex());
                    o.pushKV("vout", where->n);
                }
                o.pushKV("script", HexStr(gemfinal::LockScript(t.end, t.owner)));
                r.push_back(o);
            }
            return r;
        },
    };
}

static RPCMethod maketicket()
{
    return RPCMethod{
        "maketicket",
        "The two outputs that make a ticket, for a transaction that pays them: the locked GEM, and the\n"
        "record that says what they are. The record names the output of the GEM, so it must be placed\n"
        "at \"vout\". Nothing is sent; sign and send the transaction with the owner's key as usual.\n",
        {
            {"amount", RPCArg::Type::AMOUNT, RPCArg::Optional::NO, "GEM to lock: a whole number of tickets of 100 GEM"},
            {"lock", RPCArg::Type::STR, RPCArg::Optional::NO, "7d, 30d, 3m or 6m"},
            {"validator", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator's id, from listvalidators"},
            {"owner", RPCArg::Type::STR, RPCArg::Optional::NO, "The owner's address (gem1z..., or gem2z... for a vault): only its key can spend the ticket"},
            {"vout", RPCArg::Type::NUM, RPCArg::Default{0}, "The place of the locked GEM among the transaction's outputs"},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR_HEX, "lock", "Output script of the locked GEM (witness version 3, or 6 for a vault)"},
            {RPCResult::Type::STR_HEX, "script", "The script behind it, which spending it after its end shows"},
            {RPCResult::Type::STR_HEX, "record", "Output script of the record (OP_RETURN, 0 GEM)"},
            {RPCResult::Type::NUM, "end", "Height from which the GEM can be spent again"},
        }},
        RPCExamples{HelpExampleCli("maketicket", "500 30d \"<validator id>\" \"gem1z...\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const CAmount amount{AmountFromValue(request.params[0])};
            if (amount <= 0 || amount % gemfinal::TICKET_PRICE != 0) throw JSONRPCError(RPC_INVALID_PARAMETER, "The amount must be a whole number of tickets of 100 GEM");
            const gemfinal::Lock lock{ParseLock(request.params[1])};
            const gemfinal::Id validator{ParseId(request.params[2], "validator")};
            const gemfinal::Owner owner{OwnerOf(request.params[3])};
            const int vout{request.params[4].isNull() ? 0 : request.params[4].getInt<int>()};
            if (vout < 0 || vout > 255) throw JSONRPCError(RPC_INVALID_PARAMETER, "vout must be 0 to 255");
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            const gemfinal::Validator* v{ledger.GetValidator(validator)};
            if (!v || v->removed || v->released) throw JSONRPCError(RPC_INVALID_PARAMETER, "There is no such validator");
            CheckVaults(chainman, owner);
            // The ticket goes into the next block or soon after; the rules take an end between the lock
            // time and one day more after its block, so it may wait up to 20 hours to be mined.
            const int end{chainman.ActiveChain().Height() + 1 + gemfinal::LOCK_BLOCKS[static_cast<int>(lock)] + 240};
            const auto record{gemfinal::TicketRecord(static_cast<uint8_t>(vout), lock, validator, end, owner)};
            const CScript script{gemfinal::LockScript(end, owner)};
            UniValue r(UniValue::VOBJ);
            r.pushKV("lock", HexStr(gemfinal::LockOutput(end, owner)));
            r.pushKV("script", HexStr(script));
            r.pushKV("record", HexStr(gemfinal::RecordOutput(record)));
            r.pushKV("end", end);
            return r;
        },
    };
}

static RPCMethod makebond()
{
    return RPCMethod{
        "makebond",
        "The two outputs that make a validator: its own locked GEM (the bond, at least 10,000 GEM) and the\n"
        "record, signed by the validator key, that accepts it. The bond is locked for 30 days, 6 months or 1 year,\n"
        "again and again if it renews. The owner may redeem it at any time (makebondorder): it can be spent\n"
        "7 days later, and before the end of the lock 5% of it go to the other validators and tickets.\n"
        "The bond must be placed at \"vout\" among the transaction's outputs. The validator seed is used and\n"
        "forgotten; keep it safe: it signs the checkpoints.\n",
        {
            {"amount", RPCArg::Type::AMOUNT, RPCArg::Optional::NO, "GEM of the bond, a whole number of 100 GEM"},
            {"commission", RPCArg::Type::NUM, RPCArg::Optional::NO, "Percent of the delegators' reward the validator keeps, 0 to 10"},
            {"owner", RPCArg::Type::STR, RPCArg::Optional::NO, "The address (gem1z..., or gem2z... for a vault) whose key can redeem and spend the bond"},
            {"seed", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator key's 32-byte seed (from createmldsakey)"},
            {"days", RPCArg::Type::NUM, RPCArg::Default{30}, "Days the bond is locked: 30, 180 or 365"},
            {"vout", RPCArg::Type::NUM, RPCArg::Default{0}, "The place of the bond among the transaction's outputs"},
            {"renew", RPCArg::Type::BOOL, RPCArg::Default{true}, "Lock it again for the same time at the end"},
            {"reward", RPCArg::Type::STR, RPCArg::DefaultHint{"the owner's address"}, "The address (gem1z... or gem2z...) that gets the validator's reward every day"},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR_HEX, "id", "The validator's id, which tickets name"},
            {RPCResult::Type::STR_HEX, "lock", "Output script of the bond (witness version 3, or 6 for a vault)"},
            {RPCResult::Type::STR_HEX, "script", "The script behind it"},
            {RPCResult::Type::STR_HEX, "record", "Output script of the record (OP_RETURN, 0 GEM)"},
        }},
        RPCExamples{HelpExampleCli("makebond", "10000 5 \"gem1z...\" \"<seed>\" 180")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const CAmount amount{AmountFromValue(request.params[0])};
            if (amount < gemfinal::MIN_BOND || amount % gemfinal::TICKET_PRICE != 0) throw JSONRPCError(RPC_INVALID_PARAMETER, "A bond is at least 10,000 GEM, in whole 100 GEM");
            const double percent{request.params[1].get_real()};
            const int commission{static_cast<int>(percent * 100 + 0.5)};
            if (percent < 0 || commission > gemfinal::MAX_COMMISSION_BP) throw JSONRPCError(RPC_INVALID_PARAMETER, "The commission is 0 to 10 percent");
            const gemfinal::Owner owner{OwnerOf(request.params[2])};
            const gemfinal::Owner payee{request.params[7].isNull() ? owner : OwnerOf(request.params[7])};
            const ValidatorKey key{request.params[3]};
            const int days{request.params[4].isNull() ? 30 : request.params[4].getInt<int>()};
            const auto place{std::find(gemfinal::BOND_DAYS.begin(), gemfinal::BOND_DAYS.end(), days)};
            if (place == gemfinal::BOND_DAYS.end()) throw JSONRPCError(RPC_INVALID_PARAMETER, "days must be 30, 180 or 365");
            const auto period{static_cast<uint8_t>(place - gemfinal::BOND_DAYS.begin())};
            const int vout{request.params[5].isNull() ? 0 : request.params[5].getInt<int>()};
            if (vout < 0 || vout > 255) throw JSONRPCError(RPC_INVALID_PARAMETER, "vout must be 0 to 255");
            const bool renew{request.params[6].isNull() || request.params[6].get_bool()};
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Id id{gemfinal::KeyHash(key.pub)};
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            if (const auto* v = ledger.GetValidator(id); v && !v->released) throw JSONRPCError(RPC_INVALID_PARAMETER, "This key already has a bond");
            if (ledger.IsBarred(id)) throw JSONRPCError(RPC_INVALID_PARAMETER, "This key signed two blocks at once and can never have a bond again");
            if (const int from{chainman.GetConsensus().nOpenBondHeight}; chainman.ActiveChain().Height() + 1 < from) throw JSONRPCError(RPC_INVALID_PARAMETER, strprintf("New bonds can be made from block %d", from));
            CheckVaults(chainman, owner, payee);
            const auto sig{key.Sign(gemfinal::OpenBondMessage(owner, payee, commission, period, renew))};
            UniValue r(UniValue::VOBJ);
            r.pushKV("id", id.GetHex());
            r.pushKV("lock", HexStr(gemfinal::LockOutput(0, owner)));
            r.pushKV("script", HexStr(gemfinal::LockScript(0, owner)));
            r.pushKV("record", HexStr(gemfinal::RecordOutput(gemfinal::OpenBondRecord(static_cast<uint8_t>(vout), commission, period, renew, owner, payee, key.pub, sig))));
            return r;
        },
    };
}

static RPCMethod makebondorder()
{
    return RPCMethod{
        "makebondorder",
        "The record that redeems a bond or changes whether it renews, as the output script to put in a transaction\n"
        "(OP_RETURN, 0 GEM) that also spends a plain output of the bond's owner. To redeem cannot be undone.\n",
        {
            {"validator", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator's id"},
            {"order", RPCArg::Type::STR, RPCArg::Optional::NO, "\"redeem\", \"renew\" or \"stoprenewing\""},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {{RPCResult::Type::STR_HEX, "record", "Output script of the record"}}},
        RPCExamples{HelpExampleCli("makebondorder", "\"<validator id>\" redeem")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemfinal::Id id{ParseId(request.params[0], "validator")};
            const std::string order{request.params[1].get_str()};
            if (order != "redeem" && order != "renew" && order != "stoprenewing") throw JSONRPCError(RPC_INVALID_PARAMETER, "The order is redeem, renew or stoprenewing");
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            const auto* v{ledger.GetValidator(id)};
            if (!v || v->released) throw JSONRPCError(RPC_INVALID_PARAMETER, "This validator has no bond");
            if (!v->open) throw JSONRPCError(RPC_INVALID_PARAMETER, strprintf("This bond has a fixed lock until block %d", v->end));
            if (v->exit != 0) throw JSONRPCError(RPC_INVALID_PARAMETER, "This bond is being redeemed already");
            if (order == "stoprenewing" && v->renew && chainman.ActiveChain().Height() + 1 > v->end - gemfinal::RELEASE_BLOCKS) throw JSONRPCError(RPC_INVALID_PARAMETER, "Renewing can be stopped until 7 days before the end of the lock; it is locked once more now");
            UniValue r(UniValue::VOBJ);
            r.pushKV("record", HexStr(gemfinal::RecordOutput(gemfinal::BondOrderRecord(id, order == "redeem" ? gemfinal::BondOrder::REDEEM : order == "renew" ? gemfinal::BondOrder::RENEW : gemfinal::BondOrder::STOP_RENEWING))));
            return r;
        },
    };
}

static RPCMethod makebondadd()
{
    return RPCMethod{
        "makebondadd",
        "The two outputs that add GEM to an open bond. The transaction spends the bond (its \"txid\" and \"vout\" in\n"
        "getvalidator) and other GEM, and puts all of it into the new bond. What is added counts one day later, and the whole\n"
        "bond is locked again for its lock time from that block.\n",
        {
            {"validator", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator's id"},
            {"amount", RPCArg::Type::AMOUNT, RPCArg::Optional::NO, "GEM to add, a whole number of 100 GEM"},
            {"vout", RPCArg::Type::NUM, RPCArg::Default{0}, "The place of the new bond among the transaction's outputs"},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR_AMOUNT, "bond", "GEM of the new bond"},
            {RPCResult::Type::STR_HEX, "lock", "Output script of the new bond"},
            {RPCResult::Type::STR_HEX, "record", "Output script of the record (OP_RETURN, 0 GEM)"},
        }},
        RPCExamples{HelpExampleCli("makebondadd", "\"<validator id>\" 1000")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemfinal::Id id{ParseId(request.params[0], "validator")};
            const CAmount amount{AmountFromValue(request.params[1])};
            if (amount < gemfinal::TICKET_PRICE || amount % gemfinal::TICKET_PRICE != 0) throw JSONRPCError(RPC_INVALID_PARAMETER, "Add a whole number of 100 GEM");
            const int vout{request.params[2].isNull() ? 0 : request.params[2].getInt<int>()};
            if (vout < 0 || vout > 255) throw JSONRPCError(RPC_INVALID_PARAMETER, "vout must be 0 to 255");
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            const auto* v{ledger.GetValidator(id)};
            if (!v || v->released) throw JSONRPCError(RPC_INVALID_PARAMETER, "This validator has no bond");
            if (!v->open) throw JSONRPCError(RPC_INVALID_PARAMETER, strprintf("This bond has a fixed lock until block %d and cannot grow", v->end));
            if (v->removed) throw JSONRPCError(RPC_INVALID_PARAMETER, "This validator was removed");
            if (v->exit != 0) throw JSONRPCError(RPC_INVALID_PARAMETER, "This bond is being redeemed");
            if (v->bond + amount > MAX_MONEY) throw JSONRPCError(RPC_INVALID_PARAMETER, "There are not that many GEM");
            UniValue r(UniValue::VOBJ);
            r.pushKV("bond", ValueFromAmount(v->bond + amount));
            r.pushKV("lock", HexStr(gemfinal::LockOutput(0, v->owner)));
            r.pushKV("record", HexStr(gemfinal::RecordOutput(gemfinal::BondAddRecord(static_cast<uint8_t>(vout), id))));
            return r;
        },
    };
}

static RPCMethod makeseal()
{
    return RPCMethod{
        "makeseal",
        "A validator's seal of the newest checkpoint, as the output script of a record to put in a transaction\n"
        "(OP_RETURN, 0 GEM). Answers with \"status\" only when there is nothing to sign: the key is not\n"
        "active, it already signed, or the checkpoint's time is over. Never sign two blocks of one height:\n"
        "the validator would lose its unpaid reward and its place.\n",
        {
            {"seed", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The validator key's 32-byte seed"},
        },
        RPCResult{RPCResult::Type::OBJ, "", "", {
            {RPCResult::Type::STR, "status", "sign, signed, not active, no checkpoint or late"},
            {RPCResult::Type::NUM, "height", /*optional=*/true, "The checkpoint"},
            {RPCResult::Type::STR_HEX, "hash", /*optional=*/true, "Its block"},
            {RPCResult::Type::STR_HEX, "record", /*optional=*/true, "Output script of the seal"},
        }},
        RPCExamples{HelpExampleCli("makeseal", "\"<seed>\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const ValidatorKey key{request.params[0]};
            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            const gemfinal::Id id{gemfinal::KeyHash(key.pub)};
            const gemfinal::Ledger ledger{TipLedger(chainman)};
            const CChain& chain{chainman.ActiveChain()};
            const int h{ledger.PreparedHeight()};
            UniValue r(UniValue::VOBJ);
            auto status = [&](const char* s) { r.pushKV("status", s); return r; };
            if (h < 0 || h > chain.Height()) return status("no checkpoint");
            // A seal counts in blocks h+1 to h+12; the next block must still be one of them.
            if (chain.Height() + 1 > h + gemfinal::CHECKPOINT_INTERVAL) return status("late");
            const auto& active{ledger.Active()};
            if (std::find(active.begin(), active.end(), id) == active.end()) return status("not active");
            if (ledger.HasSealed(id)) return status("signed");
            const uint256 hash{chain[h]->GetBlockHash()};
            const auto sig{key.Sign(gemfinal::SealMessage(h, hash))};
            r.pushKV("status", "sign");
            r.pushKV("height", h);
            r.pushKV("hash", hash.GetHex());
            r.pushKV("record", HexStr(gemfinal::RecordOutput(gemfinal::SealRecord(h, hash, key.pub, sig))));
            return r;
        },
    };
}

void RegisterStakeRPCCommands(CRPCTable& t)
{
    static const CRPCCommand commands[]{
        {"stake", &getstakeinfo},
        {"stake", &listvalidators},
        {"stake", &listtickets},
        {"stake", &maketicket},
        {"stake", &makebond},
        {"stake", &makeseal},
        {"stake", &getvalidator},
        {"stake", &makename},
        {"stake", &makebondorder},
        {"stake", &makebondadd},
    };
    for (const auto& c : commands) {
        t.appendCommand(c.name, &c);
    }
}
