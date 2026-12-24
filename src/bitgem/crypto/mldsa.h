// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CRYPTO_MLDSA_H
#define BITGEM_CRYPTO_MLDSA_H

#include <cstddef>
#include <span>
#include <string_view>

/**
 * ML-DSA-44 (FIPS 204), the signature scheme of Bitgem.
 *
 * A thin layer over mldsa-native. Every signature uses the FIPS 204 context
 * string "Bitgem", so a Bitgem signature is never valid in another system that
 * uses ML-DSA, and the other way round.
 */
namespace mldsa44 {

inline constexpr size_t SEED_SIZE{32};
inline constexpr size_t PUBLIC_KEY_SIZE{1312};
inline constexpr size_t SECRET_KEY_SIZE{2560};
inline constexpr size_t SIGNATURE_SIZE{2420};
inline constexpr size_t RANDOM_SIZE{32};

/** FIPS 204 context string of every Bitgem signature. */
inline constexpr std::string_view CONTEXT{"Bitgem"};

/** Make a key pair from a 32-byte seed. The same seed always gives the same keys. */
[[nodiscard]] bool KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE> seed,
                                   std::span<unsigned char, PUBLIC_KEY_SIZE> public_key,
                                   std::span<unsigned char, SECRET_KEY_SIZE> secret_key);

/**
 * Sign a message. Pass fresh random bytes as randomness ("hedged" signing,
 * which protects against some side channel attacks). All zero bytes give the
 * deterministic variant of FIPS 204.
 */
[[nodiscard]] bool Sign(std::span<unsigned char, SIGNATURE_SIZE> signature,
                        std::span<const unsigned char> message,
                        std::span<const unsigned char, SECRET_KEY_SIZE> secret_key,
                        std::span<const unsigned char, RANDOM_SIZE> randomness);

/** Check a signature. Inputs of the wrong size are invalid, not an error. */
[[nodiscard]] bool Verify(std::span<const unsigned char> signature,
                          std::span<const unsigned char> message,
                          std::span<const unsigned char> public_key);

} // namespace mldsa44

#endif // BITGEM_CRYPTO_MLDSA_H
