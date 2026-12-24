// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/crypto/mldsa.h>

#include <mldsa_native.h>

#include <array>
#include <cstdint>

static_assert(mldsa44::PUBLIC_KEY_SIZE == MLDSA44_PUBLICKEYBYTES);
static_assert(mldsa44::SECRET_KEY_SIZE == MLDSA44_SECRETKEYBYTES);
static_assert(mldsa44::SIGNATURE_SIZE == MLDSA44_BYTES);
static_assert(mldsa44::SEED_SIZE == MLDSA_SEEDBYTES);
static_assert(mldsa44::RANDOM_SIZE == MLDSA_RNDBYTES);

namespace mldsa44 {
namespace {

/** FIPS 204, Algorithm 2: M' = 0 || length of the context || context || M. */
constexpr auto DOMAIN_PREFIX{[] {
    std::array<uint8_t, 2 + CONTEXT.size()> prefix{0, static_cast<uint8_t>(CONTEXT.size())};
    for (size_t i{0}; i < CONTEXT.size(); ++i) prefix[2 + i] = static_cast<uint8_t>(CONTEXT[i]);
    return prefix;
}()};

} // namespace

bool KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE> seed,
                     std::span<unsigned char, PUBLIC_KEY_SIZE> public_key,
                     std::span<unsigned char, SECRET_KEY_SIZE> secret_key)
{
    return bitgem_mldsa44_keypair_internal(public_key.data(), secret_key.data(), seed.data()) == 0;
}

bool Sign(std::span<unsigned char, SIGNATURE_SIZE> signature,
          std::span<const unsigned char> message,
          std::span<const unsigned char, SECRET_KEY_SIZE> secret_key,
          std::span<const unsigned char, RANDOM_SIZE> randomness)
{
    return bitgem_mldsa44_signature_internal(signature.data(), message.data(), message.size(),
                                             DOMAIN_PREFIX.data(), DOMAIN_PREFIX.size(),
                                             randomness.data(), secret_key.data(), /*externalmu=*/0) == 0;
}

bool Verify(std::span<const unsigned char> signature,
            std::span<const unsigned char> message,
            std::span<const unsigned char> public_key)
{
    if (signature.size() != SIGNATURE_SIZE || public_key.size() != PUBLIC_KEY_SIZE) return false;
    return bitgem_mldsa44_verify_internal(signature.data(), message.data(), message.size(),
                                          DOMAIN_PREFIX.data(), DOMAIN_PREFIX.size(),
                                          public_key.data(), /*externalmu=*/0) == 0;
}

} // namespace mldsa44
