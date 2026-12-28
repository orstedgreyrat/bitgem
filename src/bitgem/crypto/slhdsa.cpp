// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/crypto/slhdsa.h>

#include <crypto/hmac_sha256.h>
#include <crypto/sha256.h>
#include <support/cleanse.h>

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <optional>

extern "C" {
#include <shim.h>
#include <crypto/slh_dsa.h>
#include <slh_dsa_local.h>
#include <slh_dsa_key.h>
}

// What OpenSSL's SLH-DSA code needs for hashing (src/openssl-slhdsa/shim/shim.h), over the SHA-256 of the node.

struct shim_md_st { };
struct shim_mac_st { };

/**
 * SHA-256. Nearly every hash of SLH-DSA begins with the same 64 bytes, the public seed and zeros,
 * so the state after such a block is kept: that halves the work.
 */
struct shim_md_ctx_st {
    CSHA256 hash;
    std::array<unsigned char, 64> block;
    size_t filled{0};
    bool past{false};
    std::array<unsigned char, 64> known;
    std::optional<CSHA256> after;

    void Reset()
    {
        filled = 0;
        past = false;
        hash.Reset();
    }
    void Write(const unsigned char* data, size_t len)
    {
        if (!past) {
            const size_t n{std::min(len, block.size() - filled)};
            if (n > 0) std::memcpy(block.data() + filled, data, n);
            filled += n;
            data += n;
            len -= n;
            if (filled < block.size()) return;
            past = true;
            if (!after || known != block) {
                known = block;
                after.emplace().Write(block.data(), block.size());
            }
            hash = *after;
        }
        if (len > 0) hash.Write(data, len);
    }
    void Finalize(unsigned char* out)
    {
        if (!past && filled > 0) hash.Write(block.data(), filled);
        hash.Finalize(out);
    }
};

struct shim_mac_ctx_st {
    std::optional<CHMAC_SHA256> mac;
};

extern "C" {
int EVP_DigestInit_ex2(EVP_MD_CTX* ctx, const EVP_MD*, const OSSL_PARAM*) { ctx->Reset(); return 1; }
int EVP_DigestUpdate(EVP_MD_CTX* ctx, const void* data, size_t len) { ctx->Write(static_cast<const unsigned char*>(data), len); return 1; }
int EVP_DigestFinal_ex(EVP_MD_CTX* ctx, unsigned char* out, unsigned int* len)
{
    ctx->Finalize(out);
    if (len) *len = CSHA256::OUTPUT_SIZE;
    return 1;
}
int EVP_DigestFinalXOF(EVP_MD_CTX*, unsigned char*, size_t) { return 0; }
int EVP_MD_get_size(const EVP_MD*) { return CSHA256::OUTPUT_SIZE; }
const char* EVP_MD_get0_name(const EVP_MD*) { return "SHA2-256"; }
int EVP_MAC_init(EVP_MAC_CTX* ctx, const unsigned char* key, size_t len, const OSSL_PARAM*) { ctx->mac.emplace(key, len); return 1; }
int EVP_MAC_update(EVP_MAC_CTX* ctx, const unsigned char* data, size_t len) { ctx->mac->Write(data, len); return 1; }
int EVP_MAC_final(EVP_MAC_CTX* ctx, unsigned char* out, size_t* len, size_t size)
{
    if (size < CHMAC_SHA256::OUTPUT_SIZE) return 0;
    ctx->mac->Finalize(out);
    if (len) *len = CHMAC_SHA256::OUTPUT_SIZE;
    return 1;
}
int PKCS1_MGF1(unsigned char* mask, long len, const unsigned char* seed, long seed_len, const EVP_MD*)
{
    if (len < 0 || seed_len < 0) return -1;
    for (uint32_t i = 0; len > 0; ++i) {
        unsigned char count[4], part[CSHA256::OUTPUT_SIZE];
        OPENSSL_store_u32_be(count, i);
        CSHA256().Write(seed, seed_len).Write(count, sizeof(count)).Finalize(part);
        const long n{std::min<long>(len, sizeof(part))};
        std::memcpy(mask, part, n);
        mask += n;
        len -= n;
    }
    return 0;
}
void OPENSSL_cleanse(void* p, size_t len) { memory_cleanse(p, len); }
} // extern "C"

namespace slhdsa {
namespace {
const uint8_t* Context() { return reinterpret_cast<const uint8_t*>(CONTEXT.data()); }

/** A key of OpenSSL's kind with all that a computation needs. Erased at the end. */
class Engine
{
    shim_md_st m_md;
    shim_md_ctx_st m_hash;
    shim_mac_ctx_st m_mac;
    SLH_DSA_KEY m_key{};
    SLH_DSA_HASH_CTX m_ctx{};

public:
    Engine()
    {
        m_key.params = ossl_slh_dsa_params_get("SLH-DSA-SHA2-128s");
        m_key.adrs_func = ossl_slh_get_adrs_fn(/*is_compressed=*/1);
        m_key.hash_func = ossl_slh_get_hash_fn(/*is_shake=*/0);
        m_key.md = m_key.md_big = &m_md;
        m_ctx.key = &m_key;
        m_ctx.md_ctx = m_ctx.md_big_ctx = &m_hash;
        m_ctx.hmac_ctx = &m_mac;
    }
    ~Engine()
    {
        OPENSSL_cleanse(&m_hash, sizeof(m_hash));
        OPENSSL_cleanse(&m_mac, sizeof(m_mac));
        OPENSSL_cleanse(&m_key, sizeof(m_key));
        OPENSSL_cleanse(&m_ctx, sizeof(m_ctx));
    }
    Engine(const Engine&) = delete;
    Engine& operator=(const Engine&) = delete;

    void SetSecret(const unsigned char* secret, size_t len)
    {
        std::memcpy(m_key.priv, secret, len);
        m_key.has_priv = 1;
        m_key.pub = SLH_DSA_PUB(&m_key);
    }
    void SetPublic(const unsigned char* pub)
    {
        std::memcpy(SLH_DSA_PUB(&m_key), pub, PUBLIC_KEY_SIZE);
        m_key.pub = SLH_DSA_PUB(&m_key);
    }
    SLH_DSA_KEY& Key() { return m_key; }
    SLH_DSA_HASH_CTX* Ctx() { return &m_ctx; }
};
} // namespace

bool KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE> seed,
                     std::span<unsigned char, PUBLIC_KEY_SIZE> public_key,
                     std::span<unsigned char, SECRET_KEY_SIZE> secret_key)
{
    Engine e;
    SLH_DSA_KEY& key{e.Key()};
    e.SetSecret(seed.data(), SEED_SIZE);
    // FIPS 205 algorithm 18, as slh_dsa_compute_pk_root() in OpenSSL: the root of the highest tree.
    uint8_t adrs[SLH_ADRS_SIZE];
    key.adrs_func->zero(adrs);
    key.adrs_func->set_layer_address(adrs, key.params->d - 1);
    if (!ossl_slh_xmss_node(e.Ctx(), SLH_DSA_SK_SEED(&key), 0, key.params->hm, SLH_DSA_PK_SEED(&key), adrs, SLH_DSA_PK_ROOT(&key), key.params->n)) return false;
    std::memcpy(secret_key.data(), key.priv, SECRET_KEY_SIZE);
    std::memcpy(public_key.data(), key.pub, PUBLIC_KEY_SIZE);
    return true;
}

bool Sign(std::span<unsigned char, SIGNATURE_SIZE> signature,
          std::span<const unsigned char> message,
          std::span<const unsigned char, SECRET_KEY_SIZE> secret_key,
          std::span<const unsigned char, RANDOM_SIZE> randomness)
{
    Engine e;
    e.SetSecret(secret_key.data(), SECRET_KEY_SIZE);
    size_t len{0};
    return ossl_slh_dsa_sign(e.Ctx(), message.data(), message.size(), Context(), CONTEXT.size(), randomness.data(), /*encode=*/1,
                             signature.data(), &len, signature.size()) == 1 && len == SIGNATURE_SIZE;
}

bool Verify(std::span<const unsigned char> signature,
            std::span<const unsigned char> message,
            std::span<const unsigned char> public_key)
{
    if (signature.size() != SIGNATURE_SIZE || public_key.size() != PUBLIC_KEY_SIZE) return false;
    Engine e;
    e.SetPublic(public_key.data());
    return ossl_slh_dsa_verify(e.Ctx(), message.data(), message.size(), Context(), CONTEXT.size(), /*encode=*/1,
                               signature.data(), signature.size()) == 1;
}

} // namespace slhdsa
