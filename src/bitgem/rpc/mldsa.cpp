// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// RPCs to make ML-DSA-44 keys and vault keys (ML-DSA-44 with SLH-DSA-SHA2-128s) and to sign transactions with them, until the
// wallet keeps ML-DSA keys itself.

#include <rpc/register.h> // IWYU pragma: associated

#include <addresstype.h>
#include <bitgem/crypto/mldsa.h>
#include <bitgem/crypto/slhdsa.h>
#include <bitgem/evm/calls.h>
#include <coins.h>
#include <core_io.h>
#include <crypto/sha256.h>
#include <key_io.h>
#include <node/coin.h>
#include <policy/policy.h>
#include <primitives/transaction.h>
#include <random.h>
#include <rpc/protocol.h>
#include <rpc/rawtransaction_util.h>
#include <rpc/server.h>
#include <rpc/server_util.h>
#include <rpc/util.h>
#include <script/interpreter.h>
#include <script/script.h>
#include <script/signingprovider.h>
#include <support/cleanse.h>
#include <univalue.h>
#include <util/strencodings.h>
#include <util/translation.h>

#include <array>
#include <map>
#include <vector>

namespace {
struct MLDSAKey {
    std::array<unsigned char, mldsa44::PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, mldsa44::SECRET_KEY_SIZE> sec;
    ~MLDSAKey() { memory_cleanse(sec.data(), sec.size()); }
};

void MakeKey(std::span<const unsigned char, mldsa44::SEED_SIZE> seed, MLDSAKey& key)
{
    if (!mldsa44::KeyPairFromSeed(seed, key.pub, key.sec)) throw JSONRPCError(RPC_INTERNAL_ERROR, "ML-DSA key generation failed");
}

std::vector<unsigned char> KeyHash(std::span<const unsigned char> pub)
{
    std::vector<unsigned char> hash(CSHA256::OUTPUT_SIZE);
    CSHA256().Write(pub.data(), pub.size()).Finalize(hash.data());
    return hash;
}

CTxDestination MLDSADestination(std::span<const unsigned char> pub)
{
    return WitnessUnknown{2, KeyHash(pub)};
}

/** The secret of a vault: the ML-DSA-44 seed, then the SLH-DSA seed. */
constexpr size_t VAULT_SEED_SIZE{mldsa44::SEED_SIZE + slhdsa::SEED_SIZE};

struct VaultKey {
    MLDSAKey mldsa;
    std::array<unsigned char, slhdsa::PUBLIC_KEY_SIZE> slhdsa_pub;
    std::array<unsigned char, slhdsa::SECRET_KEY_SIZE> slhdsa_sec;
    ~VaultKey() { memory_cleanse(slhdsa_sec.data(), slhdsa_sec.size()); }

    std::vector<unsigned char> Program() const
    {
        std::vector<unsigned char> hash(CSHA256::OUTPUT_SIZE);
        CSHA256().Write(mldsa.pub.data(), mldsa.pub.size()).Write(slhdsa_pub.data(), slhdsa_pub.size()).Finalize(hash.data());
        return hash;
    }
};

void MakeVaultKey(std::span<const unsigned char, VAULT_SEED_SIZE> seed, VaultKey& key)
{
    MakeKey(seed.first<mldsa44::SEED_SIZE>(), key.mldsa);
    if (!slhdsa::KeyPairFromSeed(seed.last<slhdsa::SEED_SIZE>(), key.slhdsa_pub, key.slhdsa_sec)) throw JSONRPCError(RPC_INTERNAL_ERROR, "SLH-DSA key generation failed");
}
} // namespace

static RPCMethod createvaultkey()
{
    return RPCMethod{
        "createvaultkey",
        "Create a new vault and its gem2z... address. Its coins move only with two signatures of different kinds,\n"
        "ML-DSA-44 and SLH-DSA-SHA2-128s, so a weakness in one of them does not open it. Payments from it cost more.\n"
        "The seed is the secret: whoever has it can spend everything sent to the address.\n"
        "Keep it safe and never share it. The node does not store it.\n",
        {},
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::STR, "address", "The address that receives coins"},
                {RPCResult::Type::STR_HEX, "seed", "The 80-byte secret seed: 32 bytes for ML-DSA-44, then 48 bytes for SLH-DSA"},
                {RPCResult::Type::STR_HEX, "pubkey", "The 1312-byte ML-DSA-44 public key"},
                {RPCResult::Type::STR_HEX, "slhdsapubkey", "The 32-byte SLH-DSA public key"},
                {RPCResult::Type::STR_HEX, "scriptPubKey", "The output script"},
            }},
        RPCExamples{HelpExampleCli("createvaultkey", "") + HelpExampleRpc("createvaultkey", "")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            std::array<unsigned char, VAULT_SEED_SIZE> seed;
            // GetStrongRandBytes gives at most 32 bytes at a time.
            GetStrongRandBytes(std::span{seed}.subspan(0, 32));
            GetStrongRandBytes(std::span{seed}.subspan(32, 32));
            GetStrongRandBytes(std::span{seed}.subspan(64));
            VaultKey key;
            MakeVaultKey(seed, key);
            const CTxDestination dest{WitnessUnknown{5, key.Program()}};
            UniValue result(UniValue::VOBJ);
            result.pushKV("address", EncodeDestination(dest));
            result.pushKV("seed", HexStr(seed));
            result.pushKV("pubkey", HexStr(key.mldsa.pub));
            result.pushKV("slhdsapubkey", HexStr(key.slhdsa_pub));
            result.pushKV("scriptPubKey", HexStr(GetScriptForDestination(dest)));
            memory_cleanse(seed.data(), seed.size());
            return result;
        },
    };
}

static RPCMethod createmldsakey()
{
    return RPCMethod{
        "createmldsakey",
        "Create a new quantum-resistant ML-DSA-44 key and its gem1z... address.\n"
        "The seed is the secret: whoever has it can spend everything sent to the address.\n"
        "Keep it safe and never share it. The node does not store it.\n",
        {},
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::STR, "address", "The address that receives coins"},
                {RPCResult::Type::STR_HEX, "seed", "The 32-byte secret seed"},
                {RPCResult::Type::STR_HEX, "pubkey", "The 1312-byte public key"},
                {RPCResult::Type::STR_HEX, "scriptPubKey", "The output script"},
                {RPCResult::Type::STR, "account", "The contract account of the same key (0x...)"},
            }},
        RPCExamples{HelpExampleCli("createmldsakey", "") + HelpExampleRpc("createmldsakey", "")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            std::array<unsigned char, mldsa44::SEED_SIZE> seed;
            GetStrongRandBytes(seed);
            MLDSAKey key;
            MakeKey(seed, key);
            const CTxDestination dest{MLDSADestination(key.pub)};
            UniValue result(UniValue::VOBJ);
            result.pushKV("address", EncodeDestination(dest));
            result.pushKV("seed", HexStr(seed));
            result.pushKV("pubkey", HexStr(key.pub));
            result.pushKV("scriptPubKey", HexStr(GetScriptForDestination(dest)));
            const gemevm::address account{gemevm::AccountOf(key.pub)};
            result.pushKV("account", "0x" + HexStr(account.bytes));
            memory_cleanse(seed.data(), seed.size());
            return result;
        },
    };
}

static RPCMethod signrawtransactionwithmldsakey()
{
    return RPCMethod{
        "signrawtransactionwithmldsakey",
        "Sign the inputs of a raw transaction that spend from ML-DSA addresses (gem1z...) and vaults (gem2z...).\n"
        "Every input must be known, from the UTXO set, the mempool, or the prevtxs argument,\n"
        "because an ML-DSA signature covers the amounts and scripts of all spent outputs.\n"
        "The signature hash type is SIGHASH_DEFAULT (all inputs and outputs).\n"
        "With \"call\", the first input carries the data of a contract call for the transaction's\n"
        "call output (OP_4 <20-byte address>), and its signature covers that data.\n",
        {
            {"hexstring", RPCArg::Type::STR, RPCArg::Optional::NO, "The transaction hex string"},
            {"seeds", RPCArg::Type::ARR, RPCArg::Optional::NO, "The 32-byte seeds from createmldsakey and the 80-byte seeds from createvaultkey",
                {
                    {"seed", RPCArg::Type::STR_HEX, RPCArg::Optional::OMITTED, "A seed"},
                },
            },
            {"prevtxs", RPCArg::Type::ARR, RPCArg::Optional::OMITTED, "The previous outputs this transaction spends that are not yet in the chain",
                {
                    {"", RPCArg::Type::OBJ, RPCArg::Optional::OMITTED, "",
                        {
                            {"txid", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The transaction id"},
                            {"vout", RPCArg::Type::NUM, RPCArg::Optional::NO, "The output number"},
                            {"scriptPubKey", RPCArg::Type::STR_HEX, RPCArg::Optional::NO, "The output script"},
                            {"amount", RPCArg::Type::AMOUNT, RPCArg::Optional::NO, "The amount spent"},
                        },
                    },
                },
            },
            {"call", RPCArg::Type::OBJ, RPCArg::Optional::OMITTED, "A contract call (docs/CONTRACTS.md 3.2)",
                {
                    {"gaslimit", RPCArg::Type::NUM, RPCArg::Optional::NO, "The most gas the call may use"},
                    {"gasprice", RPCArg::Type::NUM, RPCArg::Default{gemevm::MIN_GAS_PRICE}, "Ors per gas, at least 1; the fee must cover gaslimit times gasprice"},
                    {"value", RPCArg::Type::AMOUNT, RPCArg::Default{0}, "GEM the call sends from the caller's account"},
                    {"data", RPCArg::Type::STR_HEX, RPCArg::Default{""}, "The input bytes (the code, for a new contract)"},
                },
            },
        },
        RPCResult{
            RPCResult::Type::OBJ, "", "",
            {
                {RPCResult::Type::STR_HEX, "hex", "The hex-encoded raw transaction with signature(s)"},
                {RPCResult::Type::BOOL, "complete", "If the transaction has a complete set of signatures"},
                {RPCResult::Type::ARR, "errors", /*optional=*/true, "Script verification errors (if there are any)",
                    {
                        {RPCResult::Type::OBJ, "", "",
                            {
                                {RPCResult::Type::STR_HEX, "txid", "The hash of the referenced, previous transaction"},
                                {RPCResult::Type::NUM, "vout", "The index of the output to spent and used as input"},
                                {RPCResult::Type::ARR, "witness", "", {{RPCResult::Type::STR_HEX, "witness", ""}}},
                                {RPCResult::Type::STR_HEX, "scriptSig", "The hex-encoded signature script"},
                                {RPCResult::Type::NUM, "sequence", "Script sequence number"},
                                {RPCResult::Type::STR, "error", "Verification or signing error related to the input"},
                            }},
                    }},
            }},
        RPCExamples{HelpExampleCli("signrawtransactionwithmldsakey", "\"myhex\" \"[\\\"seed\\\"]\"")},
        [](const RPCMethod& self, const JSONRPCRequest& request) -> UniValue {
            CMutableTransaction mtx;
            if (!DecodeHexTx(mtx, request.params[0].get_str())) {
                throw JSONRPCError(RPC_DESERIALIZATION_ERROR, "TX decode failed. Make sure the tx has at least one input.");
            }

            // Keys by the program (SHA256 of the public key) of their address.
            std::map<std::vector<unsigned char>, MLDSAKey> keys;
            std::map<std::vector<unsigned char>, VaultKey> vaults;
            for (const UniValue& value : request.params[1].get_array().getValues()) {
                auto seed{TryParseHex<unsigned char>(value.get_str())};
                if (seed && seed->size() == VAULT_SEED_SIZE) {
                    VaultKey vault;
                    MakeVaultKey(std::span<const unsigned char, VAULT_SEED_SIZE>{seed->data(), VAULT_SEED_SIZE}, vault);
                    memory_cleanse(seed->data(), seed->size());
                    vaults[vault.Program()] = vault;
                    continue;
                }
                if (!seed || seed->size() != mldsa44::SEED_SIZE) throw JSONRPCError(RPC_INVALID_ADDRESS_OR_KEY, "Invalid seed: expected 32 bytes in hex, or 80 for a vault");
                MLDSAKey key;
                MakeKey(std::span<const unsigned char, mldsa44::SEED_SIZE>{seed->data(), mldsa44::SEED_SIZE}, key);
                memory_cleanse(seed->data(), seed->size());
                keys[KeyHash(key.pub)] = key;
            }

            std::map<COutPoint, Coin> coins;
            for (const CTxIn& txin : mtx.vin) coins[txin.prevout];
            node::FindCoins(EnsureAnyNodeContext(request.context), coins);
            FlatSigningProvider unused;
            ParsePrevouts(request.params[2], &unused, coins);

            std::map<int, bilingual_str> input_errors;
            std::vector<CTxOut> spent;
            for (unsigned int i = 0; i < mtx.vin.size(); ++i) {
                const Coin& coin{coins.at(mtx.vin[i].prevout)};
                if (coin.IsSpent()) {
                    input_errors[i] = Untranslated("Input not found or already spent");
                    continue;
                }
                spent.push_back(coin.out);
            }
            if (!input_errors.empty()) {
                UniValue result(UniValue::VOBJ);
                SignTransactionResultToJSON(mtx, false, coins, input_errors, result);
                return result;
            }

            std::optional<std::vector<unsigned char>> call;
            if (!request.params[3].isNull()) {
                const UniValue& c{request.params[3].get_obj()};
                RPCTypeCheckObj(c, {{"gaslimit", UniValueType(UniValue::VNUM)}}, /*fAllowNull=*/false, /*fStrict=*/false);
                const int64_t gas_limit{c.find_value("gaslimit").getInt<int64_t>()};
                const CAmount gas_price{c.find_value("gasprice").isNull() ? gemevm::MIN_GAS_PRICE : c.find_value("gasprice").getInt<int64_t>()};
                const CAmount value{c.find_value("value").isNull() ? 0 : AmountFromValue(c.find_value("value"), /*decimals=*/8)};
                const std::vector<uint8_t> data{c.find_value("data").isNull() || c.find_value("data").get_str().empty() ? std::vector<uint8_t>{} : ParseHexV(c.find_value("data"), "data")};
                call = gemevm::CallItem(gas_limit, gas_price, value, data);
            }

            PrecomputedTransactionData txdata;
            txdata.Init(mtx, std::vector<CTxOut>{spent}, /*force=*/true);
            for (unsigned int i = 0; i < mtx.vin.size(); ++i) {
                int version;
                std::vector<unsigned char> program;
                if (!spent[i].scriptPubKey.IsWitnessProgram(version, program)) continue;
                if (version == 5 && program.size() == WITNESS_V5_VAULT_SIZE) {
                    const auto vault{vaults.find(program)};
                    if (vault == vaults.end()) continue;
                    const VaultKey& key{vault->second};
                    ScriptExecutionData execdata;
                    execdata.m_annex_init = true;
                    execdata.m_annex_present = false;
                    uint256 sighash;
                    std::array<unsigned char, mldsa44::RANDOM_SIZE> random;
                    std::array<unsigned char, slhdsa::RANDOM_SIZE> slhdsa_random;
                    GetStrongRandBytes(random);
                    GetStrongRandBytes(slhdsa_random);
                    std::vector<unsigned char> sig(mldsa44::SIGNATURE_SIZE), slhdsa_sig(slhdsa::SIGNATURE_SIZE);
                    if (!SignatureHashSchnorr(sighash, execdata, mtx, i, SIGHASH_DEFAULT, SigVersion::WITNESS_V5_VAULT, txdata, MissingDataBehavior::FAIL) ||
                        !mldsa44::Sign(std::span<unsigned char, mldsa44::SIGNATURE_SIZE>{sig}, sighash, key.mldsa.sec, random) ||
                        !slhdsa::Sign(std::span<unsigned char, slhdsa::SIGNATURE_SIZE>{slhdsa_sig}, sighash, key.slhdsa_sec, slhdsa_random)) {
                        input_errors[i] = Untranslated("Signing failed");
                        continue;
                    }
                    const std::vector<std::vector<unsigned char>> items{sig, {key.mldsa.pub.begin(), key.mldsa.pub.end()}, slhdsa_sig, {key.slhdsa_pub.begin(), key.slhdsa_pub.end()}};
                    mtx.vin[i].scriptWitness = CScriptWitness{items};
                    continue;
                }
                if (version != 2 || program.size() != WITNESS_V2_MLDSA_SIZE) continue;
                const auto it{keys.find(program)};
                if (it == keys.end()) continue;
                const bool with_call{i == 0 && call};
                ScriptExecutionData execdata;
                execdata.m_annex_init = true;
                execdata.m_annex_present = with_call;
                if (with_call) execdata.m_annex_hash = (HashWriter{} << *call).GetSHA256();
                uint256 sighash;
                if (!SignatureHashSchnorr(sighash, execdata, mtx, i, SIGHASH_DEFAULT, SigVersion::WITNESS_V2_MLDSA, txdata, MissingDataBehavior::FAIL)) {
                    input_errors[i] = Untranslated("Signature hash failed");
                    continue;
                }
                std::array<unsigned char, mldsa44::RANDOM_SIZE> random;
                GetStrongRandBytes(random);
                std::vector<unsigned char> sig(mldsa44::SIGNATURE_SIZE);
                if (!mldsa44::Sign(std::span<unsigned char, mldsa44::SIGNATURE_SIZE>{sig}, sighash, it->second.sec, random)) {
                    input_errors[i] = Untranslated("Signing failed");
                    continue;
                }
                std::vector<std::vector<unsigned char>> items{sig, std::vector<unsigned char>(it->second.pub.begin(), it->second.pub.end())};
                if (with_call) items.push_back(*call);
                mtx.vin[i].scriptWitness = CScriptWitness{items};
            }

            // Check every input, the ones signed elsewhere included.
            bool complete{true};
            const CTransaction tx_const{mtx};
            PrecomputedTransactionData check_data;
            check_data.Init(tx_const, std::vector<CTxOut>{spent});
            for (unsigned int i = 0; i < mtx.vin.size(); ++i) {
                ScriptError err{SCRIPT_ERR_OK};
                if (!VerifyScript(mtx.vin[i].scriptSig, spent[i].scriptPubKey, &mtx.vin[i].scriptWitness, STANDARD_SCRIPT_VERIFY_FLAGS,
                                  TransactionSignatureChecker{&tx_const, i, spent[i].nValue, check_data, MissingDataBehavior::FAIL}, &err)) {
                    complete = false;
                    if (!input_errors.contains(i)) input_errors[i] = Untranslated(ScriptErrorString(err));
                }
            }
            UniValue result(UniValue::VOBJ);
            SignTransactionResultToJSON(mtx, complete, coins, input_errors, result);
            return result;
        },
    };
}

void RegisterMLDSARPCCommands(CRPCTable& t)
{
    static const CRPCCommand commands[]{
        {"rawtransactions", &createmldsakey},
        {"rawtransactions", &createvaultkey},
        {"rawtransactions", &signrawtransactionwithmldsakey},
    };
    for (const auto& c : commands) {
        t.appendCommand(c.name, &c);
    }
}
