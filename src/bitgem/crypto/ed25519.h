// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_CRYPTO_ED25519_H
#define BITGEM_CRYPTO_ED25519_H

#include <cstddef>

/** Ed25519 (RFC 8032), for the keys and signatures of Solana. The wallet app uses it; the node does not. */
namespace ed25519 {
/** The 32-byte public key of a 32-byte seed. */
void PublicKey(unsigned char* public32, const unsigned char* seed32);
/** The time it takes does not depend on the seed. */
void Sign(unsigned char* signature64, const unsigned char* message, size_t size, const unsigned char* seed32);
bool Verify(const unsigned char* signature64, const unsigned char* message, size_t size, const unsigned char* public32);
/** Whether 32 bytes can be a public key at all. Addresses that belong to a program cannot. */
bool IsOnCurve(const unsigned char* public32);
} // namespace ed25519

#endif // BITGEM_CRYPTO_ED25519_H
