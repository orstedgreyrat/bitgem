// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// A small C interface for the wallet app, built as bitgem-keys.dll: ML-DSA-44 for Bitgem, SLH-DSA-SHA2-128s for its vaults,
// secp256k1 with Keccak-256 for Ethereum type networks and Tron, and Ed25519 for Solana.
// All sizes are fixed; see mldsa.h. Every function with a result returns 1 for success.

#include <bitgem/crypto/ed25519.h>
#include <bitgem/crypto/mldsa.h>
#include <bitgem/crypto/slhdsa.h>
#include <crypto/common.h>
#include <crypto/ripemd160.h>
#include <crypto/sha256.h>
#include <crypto/sha3.h>

#include <secp256k1.h>
#include <secp256k1_recovery.h>

#include <cstdint>
#include <cstdlib>
#include <cstring>

#ifdef _WIN32
#include <windows.h>
#include <bcrypt.h>
static void GetStrongRandomBytes32(unsigned char* out)
{
    if (BCryptGenRandom(nullptr, out, 32, BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) std::abort();
}
#else
#include <sys/random.h>
static void GetStrongRandomBytes32(unsigned char* out) { if (getentropy(out, 32) != 0) std::abort(); }
#endif

#ifdef _WIN32
#define BITGEM_EXPORT extern "C" __declspec(dllexport)
#else
#define BITGEM_EXPORT extern "C" __attribute__((visibility("default")))
#endif

BITGEM_EXPORT int bitgem_keypair(const unsigned char* seed, unsigned char* public_key, unsigned char* secret_key)
{
    using namespace mldsa44;
    return KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE>{seed, SEED_SIZE},
                           std::span<unsigned char, PUBLIC_KEY_SIZE>{public_key, PUBLIC_KEY_SIZE},
                           std::span<unsigned char, SECRET_KEY_SIZE>{secret_key, SECRET_KEY_SIZE});
}

BITGEM_EXPORT int bitgem_sign(unsigned char* signature, const unsigned char* hash32, const unsigned char* secret_key, const unsigned char* random32)
{
    using namespace mldsa44;
    return Sign(std::span<unsigned char, SIGNATURE_SIZE>{signature, SIGNATURE_SIZE},
                std::span<const unsigned char>{hash32, 32},
                std::span<const unsigned char, SECRET_KEY_SIZE>{secret_key, SECRET_KEY_SIZE},
                std::span<const unsigned char, RANDOM_SIZE>{random32, RANDOM_SIZE});
}

BITGEM_EXPORT int bitgem_verify(const unsigned char* signature, const unsigned char* hash32, const unsigned char* public_key)
{
    using namespace mldsa44;
    return Verify({signature, SIGNATURE_SIZE}, {hash32, 32}, {public_key, PUBLIC_KEY_SIZE});
}

// The second signature of a vault (gem2z...): SLH-DSA-SHA2-128s, sizes in slhdsa.h. It is millions of SHA-256, so the
// instructions that the processor has for it are looked for first.
static void FastHash() { [[maybe_unused]] static const auto how{SHA256AutoDetect()}; }

BITGEM_EXPORT int bitgem_slh_keypair(const unsigned char* seed48, unsigned char* public32, unsigned char* secret64)
{
    using namespace slhdsa;
    FastHash();
    return KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE>{seed48, SEED_SIZE},
                           std::span<unsigned char, PUBLIC_KEY_SIZE>{public32, PUBLIC_KEY_SIZE},
                           std::span<unsigned char, SECRET_KEY_SIZE>{secret64, SECRET_KEY_SIZE});
}

BITGEM_EXPORT int bitgem_slh_sign(unsigned char* signature7856, const unsigned char* hash32, const unsigned char* secret64, const unsigned char* random16)
{
    using namespace slhdsa;
    FastHash();
    return Sign(std::span<unsigned char, SIGNATURE_SIZE>{signature7856, SIGNATURE_SIZE},
                std::span<const unsigned char>{hash32, 32},
                std::span<const unsigned char, SECRET_KEY_SIZE>{secret64, SECRET_KEY_SIZE},
                std::span<const unsigned char, RANDOM_SIZE>{random16, RANDOM_SIZE});
}

BITGEM_EXPORT int bitgem_slh_verify(const unsigned char* signature7856, const unsigned char* hash32, const unsigned char* public32)
{
    using namespace slhdsa;
    return Verify({signature7856, SIGNATURE_SIZE}, {hash32, 32}, {public32, PUBLIC_KEY_SIZE});
}

// Ethereum type networks: secp256k1 keys (the library that Bitcoin Core uses) and the
// original Keccak-256, which differs from SHA3-256 only in its padding byte.

namespace {
const secp256k1_context* Context()
{
    static secp256k1_context* const ctx = [] {
        auto* c = secp256k1_context_create(SECP256K1_CONTEXT_NONE);
        unsigned char seed[32];
        GetStrongRandomBytes32(seed);
        if (!secp256k1_context_randomize(c, seed)) std::abort();
        return c;
    }();
    return ctx;
}
} // namespace

BITGEM_EXPORT void bitgem_ripemd160(const unsigned char* data, size_t size, unsigned char* out20)
{
    CRIPEMD160().Write(data, size).Finalize(out20);
}

BITGEM_EXPORT void bitgem_keccak256(const unsigned char* data, size_t size, unsigned char* out32)
{
    constexpr size_t RATE{136};
    uint64_t st[25]{};
    const auto absorb = [&](const unsigned char* block) {
        for (size_t i = 0; i < RATE / 8; ++i) st[i] ^= ReadLE64(block + 8 * i);
        KeccakF(st);
    };
    for (; size >= RATE; data += RATE, size -= RATE) absorb(data);
    unsigned char last[RATE]{};
    if (size) std::memcpy(last, data, size);
    last[size] ^= 0x01;
    last[RATE - 1] ^= 0x80;
    absorb(last);
    for (int i = 0; i < 4; ++i) WriteLE64(out32 + 8 * i, st[i]);
}

/** The 65-byte public key (04 || x || y). Fails if the secret is not a valid key. */
BITGEM_EXPORT int bitgem_secp_public(const unsigned char* secret32, unsigned char* public65)
{
    secp256k1_pubkey pub;
    if (!secp256k1_ec_pubkey_create(Context(), &pub, secret32)) return 0;
    size_t size{65};
    return secp256k1_ec_pubkey_serialize(Context(), public65, &size, &pub, SECP256K1_EC_UNCOMPRESSED);
}

/** secret = secret + tweak, for BIP 32. */
BITGEM_EXPORT int bitgem_secp_add(unsigned char* secret32, const unsigned char* tweak32)
{
    return secp256k1_ec_seckey_tweak_add(Context(), secret32, tweak32);
}

/** r || s || recovery id, with the deterministic nonce of RFC 6979 and a low s. */
BITGEM_EXPORT int bitgem_secp_sign(const unsigned char* secret32, const unsigned char* hash32, unsigned char* signature65)
{
    secp256k1_ecdsa_recoverable_signature sig;
    if (!secp256k1_ecdsa_sign_recoverable(Context(), &sig, hash32, secret32, nullptr, nullptr)) return 0;
    int recid{0};
    if (!secp256k1_ecdsa_recoverable_signature_serialize_compact(Context(), signature65, &recid, &sig)) return 0;
    signature65[64] = static_cast<unsigned char>(recid);
    return 1;
}

// Solana

BITGEM_EXPORT void bitgem_ed25519_public(const unsigned char* seed32, unsigned char* public32) { ed25519::PublicKey(public32, seed32); }
BITGEM_EXPORT void bitgem_ed25519_sign(const unsigned char* seed32, const unsigned char* message, size_t size, unsigned char* signature64) { ed25519::Sign(signature64, message, size, seed32); }
BITGEM_EXPORT int bitgem_ed25519_verify(const unsigned char* signature64, const unsigned char* message, size_t size, const unsigned char* public32) { return ed25519::Verify(signature64, message, size, public32); }
BITGEM_EXPORT int bitgem_ed25519_on_curve(const unsigned char* public32) { return ed25519::IsOnCurve(public32); }

/** The public key that made a signature. */
BITGEM_EXPORT int bitgem_secp_recover(const unsigned char* signature65, const unsigned char* hash32, unsigned char* public65)
{
    secp256k1_ecdsa_recoverable_signature sig;
    secp256k1_pubkey pub;
    if (signature65[64] > 3 || !secp256k1_ecdsa_recoverable_signature_parse_compact(Context(), &sig, signature65, signature65[64])) return 0;
    if (!secp256k1_ecdsa_recover(Context(), &pub, &sig, hash32)) return 0;
    size_t size{65};
    return secp256k1_ec_pubkey_serialize(Context(), public65, &size, &pub, SECP256K1_EC_UNCOMPRESSED);
}
