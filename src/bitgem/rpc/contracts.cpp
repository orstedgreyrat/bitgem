// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// RPC for the account state of the contracts (docs/CONTRACTS.md): read an account or a storage
// slot, and run a call that changes nothing (as Ethereum's eth_call).

#include <rpc/register.h> // IWYU pragma: associated

#include <bitgem/evm/executor.h>
#include <bitgem/evm/store.h>
#include <chain.h>
#include <consensus/amount.h>
#include <core_io.h>
#include <node/context.h>
#include <rpc/server.h>
#include <rpc/server_util.h>
#include <rpc/util.h>
#include <univalue.h>
#include <util/strencodings.h>
#include <validation.h>

#include <cstring>
#include <string>
#include <vector>

namespace {

gemevm::address ParseAccount(const UniValue& v, const std::string& name)
{
    std::string s{v.get_str()};
    if (s.starts_with("0x") || s.starts_with("0X")) s = s.substr(2);
    const auto bytes{TryParseHex<unsigned char>(s)};
    if (!bytes || bytes->size() != 20) throw JSONRPCError(RPC_INVALID_PARAMETER, name + " must be a 20-byte address (0x and 40 hex digits)");
    gemevm::address a;
    std::memcpy(a.bytes, bytes->data(), 20);
    return a;
}

gemevm::bytes32 ParseWord(const UniValue& v, const std::string& name)
{
    std::string s{v.get_str()};
    if (s.starts_with("0x") || s.starts_with("0X")) s = s.substr(2);
    if (s.size() > 64) throw JSONRPCError(RPC_INVALID_PARAMETER, name + " must be at most 32 bytes");
    s.insert(0, 64 - s.size(), '0');
    const auto bytes{TryParseHex<unsigned char>(s)};
    if (!bytes) throw JSONRPCError(RPC_INVALID_PARAMETER, name + " must be hex");
    gemevm::bytes32 w;
    std::memcpy(w.bytes, bytes->data(), 32);
    return w;
}

std::string Hex0x(std::span<const uint8_t> b) { return "0x" + HexStr(b); }

const char* StatusName(evmc_status_code s)
{
    switch (s) {
    case EVMC_SUCCESS: return "success";
    case EVMC_REVERT: return "revert";
    case EVMC_OUT_OF_GAS: return "out of gas";
    default: return "failure";
    }
}

} // namespace

static RPCMethod getaccount()
{
    return RPCMethod{
        "getaccount",
        "The contract account at an address, in the state of the chain tip.\n",
        {
            {"address", RPCArg::Type::STR, RPCArg::Optional::NO, "The 20-byte address (0x...)"},
        },
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::STR, "address", "The address"},
                {RPCResult::Type::BOOL, "exists", "Whether the account exists"},
                {RPCResult::Type::STR_AMOUNT, "balance", "GEM in the account"},
                {RPCResult::Type::NUM, "nonce", "Calls made from it, or contracts it made"},
                {RPCResult::Type::NUM, "codesize", "Bytes of contract code (0 for a key's account)"},
                {RPCResult::Type::BOOL, "closed", "A contract that deleted itself: the address takes nothing any more"},
                {RPCResult::Type::STR_HEX, "codehash", "Keccak-256 of the code"},
                {RPCResult::Type::STR_HEX, "block", "The block whose state this is"},
                {RPCResult::Type::STR_HEX, "stateroot", "The root of that state"},
            }},
        RPCExamples{HelpExampleCli("getaccount", "\"0x00000000000000000000000000000000000000ab\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemevm::address a{ParseAccount(request.params[0], "address")};
            LOCK(cs_main);
            gemevm::Accounts& accounts{gemevm::NodeAccounts()};
            const gemevm::Account* x{accounts.state.Find(a)};
            UniValue r(UniValue::VOBJ);
            r.pushKV("address", Hex0x(a.bytes));
            r.pushKV("exists", x != nullptr);
            r.pushKV("balance", ValueFromAmount(x ? x->balance : 0));
            r.pushKV("nonce", x ? x->nonce : 0);
            r.pushKV("codesize", uint64_t(x ? x->code.size() : 0));
            r.pushKV("closed", x != nullptr && x->closed);
            const gemevm::bytes32 code_hash{x ? x->code_hash : gemevm::CodeHash({})};
            r.pushKV("codehash", HexStr(code_hash.bytes));
            r.pushKV("block", accounts.best.GetHex());
            r.pushKV("stateroot", accounts.state.Root().GetHex());
            return r;
        },
    };
}

static RPCMethod getstorage()
{
    return RPCMethod{
        "getstorage",
        "One 32-byte storage slot of a contract, in the state of the chain tip.\n",
        {
            {"address", RPCArg::Type::STR, RPCArg::Optional::NO, "The contract (0x...)"},
            {"slot", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The slot, up to 32 bytes"},
        },
        RPCResult{RPCResult::Type::STR_HEX, "", "The 32-byte value"},
        RPCExamples{HelpExampleCli("getstorage", "\"0x00000000000000000000000000000000000000ab\" 0")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const gemevm::address a{ParseAccount(request.params[0], "address")};
            const gemevm::bytes32 key{ParseWord(request.params[1], "slot")};
            LOCK(cs_main);
            return HexStr(gemevm::NodeAccounts().state.Storage(a, key).bytes);
        },
    };
}

static RPCMethod callcontract()
{
    return RPCMethod{
        "callcontract",
        "Run a contract call on the state of the chain tip without changing anything (as eth_call).\n"
        "Nothing is signed or sent; use it to read a contract, or to try a call before sending it.\n",
        {
            {"to", RPCArg::Type::STR, RPCArg::Optional::NO, "The contract (0x...), or \"-\" to try making one"},
            {"data", RPCArg::Type::STR_HEX, RPCArg::Default{""}, "The input bytes"},
            {"from", RPCArg::Type::STR, RPCArg::Default{"0x0000000000000000000000000000000000000000"}, "The caller (0x...)"},
            {"value", RPCArg::Type::AMOUNT, RPCArg::Default{0}, "GEM the call sends"},
            {"gaslimit", RPCArg::Type::NUM, RPCArg::Default{30'000'000}, "The most gas it may use"},
            {"fund", RPCArg::Type::AMOUNT, RPCArg::Default{0}, "GEM the transaction puts into the caller's account first (its call output)"},
        },
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::BOOL, "valid", "Whether a block could hold this call"},
                {RPCResult::Type::STR, "error", /*optional=*/true, "Why not"},
                {RPCResult::Type::STR, "status", /*optional=*/true, "success, revert, out of gas, failure"},
                {RPCResult::Type::NUM, "gasused", /*optional=*/true, "The gas the call used"},
                {RPCResult::Type::STR_HEX, "output", /*optional=*/true, "What it returned"},
                {RPCResult::Type::STR_AMOUNT, "deposit", /*optional=*/true, "Storage deposit it would take (negative: give back)"},
                {RPCResult::Type::STR, "created", /*optional=*/true, "The address of the new contract"},
                {RPCResult::Type::NUM, "logs", /*optional=*/true, "Number of logs"},
            }},
        RPCExamples{HelpExampleCli("callcontract", "\"0x00000000000000000000000000000000000000ab\" \"70a08231\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            gemevm::Call call;
            if (const std::string to{request.params[0].get_str()}; !to.empty() && to != "-") call.to = ParseAccount(request.params[0], "to");
            if (!request.params[1].isNull() && !request.params[1].get_str().empty()) call.input = ParseHexV(request.params[1], "data");
            if (!request.params[2].isNull()) call.sender = ParseAccount(request.params[2], "from");
            if (!request.params[3].isNull()) call.value = AmountFromValue(request.params[3]);
            call.gas_limit = request.params[4].isNull() ? 30'000'000 : request.params[4].getInt<int64_t>();
            const CAmount fund{request.params[5].isNull() ? 0 : AmountFromValue(request.params[5])};

            ChainstateManager& chainman{EnsureAnyChainman(request.context)};
            LOCK(cs_main);
            gemevm::Accounts& accounts{gemevm::NodeAccounts()};
            const CBlockIndex* tip{chainman.ActiveChain().Tip()};
            const gemevm::Block block{gemevm::ContractBlock(tip, chainman.GetConsensus())};
            // Recorded as a block, so that everything is undone after. A new caller gets the deposit
            // of its account for free here, as nothing is kept.
            accounts.state.BeginBlock();
            if (!accounts.state.Exists(call.sender)) {
                accounts.state.Touch(call.sender);
                accounts.state.AddBalance(call.sender, int64_t(gemevm::ACCOUNT_BYTES) * gemevm::DEPOSIT_PER_BYTE);
            }
            if (fund > 0) accounts.state.AddBalance(call.sender, fund);
            gemevm::Receipt receipt;
            try {
                receipt = gemevm::Execute(accounts.state, block, call);
            } catch (...) {
                accounts.state.Undo(accounts.state.EndBlock());
                throw;
            }
            accounts.state.Undo(accounts.state.EndBlock());

            UniValue r(UniValue::VOBJ);
            r.pushKV("valid", receipt.valid);
            if (!receipt.valid) {
                r.pushKV("error", receipt.error);
                return r;
            }
            r.pushKV("status", receipt.outcome == gemevm::Outcome::NO_DEPOSIT ? "no deposit" : StatusName(receipt.status));
            r.pushKV("gasused", receipt.gas_used);
            r.pushKV("output", HexStr(receipt.output));
            r.pushKV("deposit", ValueFromAmount(receipt.deposit));
            if (receipt.created != gemevm::address{}) r.pushKV("created", Hex0x(receipt.created.bytes));
            r.pushKV("logs", uint64_t(receipt.logs.size()));
            return r;
        },
    };
}

static RPCMethod getcallreceipt()
{
    return RPCMethod{
        "getcallreceipt",
        "What a contract call did, once its transaction is in a block of the current chain.\n"
        "Kept for about a year of blocks; a reorganization takes it away with its block.\n",
        {
            {"txid", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The transaction with the call"},
        },
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::STR_HEX, "txid", "The transaction"},
                {RPCResult::Type::STR_HEX, "block", "The block it is in"},
                {RPCResult::Type::NUM, "height", "Its height"},
                {RPCResult::Type::STR, "from", "The caller (0x...)"},
                {RPCResult::Type::STR, "to", "The contract or account called, 0x0 to make a contract"},
                {RPCResult::Type::STR_AMOUNT, "gemin", "GEM the transaction put into the caller's account"},
                {RPCResult::Type::STR_AMOUNT, "value", "GEM the call sent"},
                {RPCResult::Type::STR, "status", "success, revert, out of gas, failure or no deposit"},
                {RPCResult::Type::NUM, "gasused", "Gas used"},
                {RPCResult::Type::STR_AMOUNT, "gasrefund", "GEM of unused gas given back to the caller's account"},
                {RPCResult::Type::STR_AMOUNT, "deposit", "Storage deposit taken (negative: given back)"},
                {RPCResult::Type::STR, "created", /*optional=*/true, "The new contract"},
                {RPCResult::Type::STR_HEX, "output", "What the call returned"},
                {RPCResult::Type::ARR, "logs", "The events of the call", {
                    {RPCResult::Type::OBJ, "", "", {
                        {RPCResult::Type::STR, "address", "The contract that wrote it"},
                        {RPCResult::Type::ARR, "topics", "", {{RPCResult::Type::STR_HEX, "", "A 32-byte topic"}}},
                        {RPCResult::Type::STR_HEX, "data", "Its data"},
                    }},
                }},
                {RPCResult::Type::ARR, "withdrawals", "GEM paid out in the settlement of the block", {
                    {RPCResult::Type::OBJ, "", "", {
                        {RPCResult::Type::NUM, "version", "Witness version of the output"},
                        {RPCResult::Type::STR_HEX, "program", "Its 32-byte program"},
                        {RPCResult::Type::STR_AMOUNT, "amount", "GEM"},
                    }},
                }},
            }},
        RPCExamples{HelpExampleCli("getcallreceipt", "\"mytxid\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            const uint256 txid{ParseHashV(request.params[0], "txid")};
            LOCK(cs_main);
            const auto c{gemevm::NodeAccounts().ReadReceipt(txid)};
            if (!c) throw JSONRPCError(RPC_INVALID_ADDRESS_OR_KEY, "No call of this transaction in the current chain");
            const gemevm::Receipt& r{c->receipt};
            UniValue o(UniValue::VOBJ);
            o.pushKV("txid", txid.GetHex());
            o.pushKV("block", c->block.GetHex());
            o.pushKV("height", c->height);
            o.pushKV("from", Hex0x(c->sender.bytes));
            o.pushKV("to", Hex0x(c->to.bytes));
            o.pushKV("gemin", ValueFromAmount(c->gem_in));
            o.pushKV("value", ValueFromAmount(c->value));
            o.pushKV("status", r.outcome == gemevm::Outcome::NO_DEPOSIT ? "no deposit" : StatusName(r.status));
            o.pushKV("gasused", r.gas_used);
            o.pushKV("gasrefund", ValueFromAmount(r.gas_refund));
            o.pushKV("deposit", ValueFromAmount(r.deposit));
            if (r.created != gemevm::address{}) o.pushKV("created", Hex0x(r.created.bytes));
            o.pushKV("output", HexStr(r.output));
            UniValue logs(UniValue::VARR);
            for (const auto& l : r.logs) {
                UniValue x(UniValue::VOBJ);
                x.pushKV("address", Hex0x(l.addr.bytes));
                UniValue topics(UniValue::VARR);
                for (const auto& t : l.topics) topics.push_back(HexStr(t.bytes));
                x.pushKV("topics", std::move(topics));
                x.pushKV("data", HexStr(l.data));
                logs.push_back(std::move(x));
            }
            o.pushKV("logs", std::move(logs));
            UniValue ws(UniValue::VARR);
            for (const auto& w : r.withdrawals) {
                UniValue x(UniValue::VOBJ);
                x.pushKV("version", int{w.witness_version});
                x.pushKV("program", HexStr(w.program.bytes));
                x.pushKV("amount", ValueFromAmount(w.value));
                ws.push_back(std::move(x));
            }
            o.pushKV("withdrawals", std::move(ws));
            return o;
        },
    };
}

void RegisterContractRPCCommands(CRPCTable& t)
{
    static const CRPCCommand commands[]{
        {"contracts", &getcallreceipt},
        {"contracts", &getaccount},
        {"contracts", &getstorage},
        {"contracts", &callcontract},
    };
    for (const auto& c : commands) {
        t.appendCommand(c.name, &c);
    }
}
