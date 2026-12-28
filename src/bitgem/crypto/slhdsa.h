// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CRYPTO_SLHDSA_H
#define BITGEM_CRYPTO_SLHDSA_H

#include <cstddef>
#include <span>
#include <string_view>

/**
 * SLH-DSA-SHA2-128s (FIPS 205), the second signature of a vault address (gem2z...).
 *
 * It rests on SHA-256 only, not on lattices like ML-DSA-44, so a weakness found in
 * one of the two does not open a vault. This is the "pure" variant of the standard,
 * without any change, over the code of OpenSSL. Every signature uses the FIPS 205 context
 * string "Bitgem", as the ML-DSA signatures do.
 */
namespace slhdsa {

/** SK.seed, SK.prf and PK.seed of FIPS 205, 16 bytes each. */
inline constexpr size_t SEED_SIZE{48};
inline constexpr size_t PUBLIC_KEY_SIZE{32};
inline constexpr size_t SECRET_KEY_SIZE{64};
inline constexpr size_t SIGNATURE_SIZE{7856};
inline constexpr size_t RANDOM_SIZE{16};

/** FIPS 205 context string of every Bitgem signature. */
inline constexpr std::string_view CONTEXT{"Bitgem"};

/** Make a key pair from a 48-byte seed. The same seed always gives the same keys. */
[[nodiscard]] bool KeyPairFromSeed(std::span<const unsigned char, SEED_SIZE> seed,
                                   std::span<unsigned char, PUBLIC_KEY_SIZE> public_key,
                                   std::span<unsigned char, SECRET_KEY_SIZE> secret_key);

/** Sign a message, with fresh random bytes as randomness ("hedged" signing). This is slow, up to seconds on a phone. */
[[nodiscard]] bool Sign(std::span<unsigned char, SIGNATURE_SIZE> signature,
                        std::span<const unsigned char> message,
                        std::span<const unsigned char, SECRET_KEY_SIZE> secret_key,
                        std::span<const unsigned char, RANDOM_SIZE> randomness);

/** Check a signature. Inputs of the wrong size are invalid, not an error. */
[[nodiscard]] bool Verify(std::span<const unsigned char> signature,
                          std::span<const unsigned char> message,
                          std::span<const unsigned char> public_key);

} // namespace slhdsa

#endif // BITGEM_CRYPTO_SLHDSA_H
