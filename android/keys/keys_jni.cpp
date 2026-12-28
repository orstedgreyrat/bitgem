// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// ML-DSA-44 for Bitgem Wallet on Android: org.bitgem.wallet.Mldsa, and SLH-DSA for its vaults: org.bitgem.wallet.Slhdsa. The same functions as bitgem-keys.dll on the PC.
// Secret keys never leave this file: Kotlin passes the seed and gets a public key or a checked signature.

#include <bitgem/crypto/mldsa.h>
#include <bitgem/crypto/slhdsa.h>
#include <crypto/sha256.h>

#include <jni.h>
#include <cstdio>

#include <array>
#include <cstdlib>
#include <cstring>

namespace {
using namespace mldsa44;

/** getentropy() needs Android 9; the app runs from Android 8. */
void Random(unsigned char* out, size_t size)
{
    FILE* f = std::fopen("/dev/urandom", "rb");
    if (f == nullptr || std::fread(out, 1, size, f) != size) std::abort();
    std::fclose(f);
}

bool Pair(JNIEnv* env, jbyteArray seed, std::array<unsigned char, PUBLIC_KEY_SIZE>& pub, std::array<unsigned char, SECRET_KEY_SIZE>& sec)
{
    if (seed == nullptr || env->GetArrayLength(seed) != (jsize)SEED_SIZE) return false;
    std::array<unsigned char, SEED_SIZE> s;
    env->GetByteArrayRegion(seed, 0, SEED_SIZE, reinterpret_cast<jbyte*>(s.data()));
    bool ok = KeyPairFromSeed(s, pub, sec);
    std::memset(s.data(), 0, s.size());
    return ok;
}

jbyteArray Out(JNIEnv* env, const unsigned char* data, size_t size)
{
    auto a = env->NewByteArray((jsize)size);
    env->SetByteArrayRegion(a, 0, (jsize)size, reinterpret_cast<const jbyte*>(data));
    return a;
}
} // namespace

extern "C" JNIEXPORT jbyteArray JNICALL Java_org_bitgem_wallet_Mldsa_publicKey(JNIEnv* env, jclass, jbyteArray seed)
{
    std::array<unsigned char, PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, SECRET_KEY_SIZE> sec;
    bool ok = Pair(env, seed, pub, sec);
    std::memset(sec.data(), 0, sec.size());
    return ok ? Out(env, pub.data(), pub.size()) : nullptr;
}

/** Signs a 32-byte hash and checks the signature before giving it back. Null if anything fails. */
extern "C" JNIEXPORT jbyteArray JNICALL Java_org_bitgem_wallet_Mldsa_sign(JNIEnv* env, jclass, jbyteArray seed, jbyteArray hash)
{
    if (hash == nullptr || env->GetArrayLength(hash) != 32) return nullptr;
    std::array<unsigned char, 32> h;
    env->GetByteArrayRegion(hash, 0, 32, reinterpret_cast<jbyte*>(h.data()));
    std::array<unsigned char, PUBLIC_KEY_SIZE> pub;
    std::array<unsigned char, SECRET_KEY_SIZE> sec;
    if (!Pair(env, seed, pub, sec)) { std::memset(sec.data(), 0, sec.size()); return nullptr; }
    std::array<unsigned char, RANDOM_SIZE> random;
    Random(random.data(), random.size());
    std::array<unsigned char, SIGNATURE_SIZE> sig;
    bool ok = Sign(sig, h, sec, random) && Verify(sig, h, pub);
    std::memset(sec.data(), 0, sec.size());
    return ok ? Out(env, sig.data(), sig.size()) : nullptr;
}

extern "C" JNIEXPORT jboolean JNICALL Java_org_bitgem_wallet_Mldsa_verify(JNIEnv* env, jclass, jbyteArray sig, jbyteArray hash, jbyteArray pub)
{
    if (sig == nullptr || hash == nullptr || pub == nullptr || env->GetArrayLength(sig) != (jsize)SIGNATURE_SIZE || env->GetArrayLength(hash) != 32 || env->GetArrayLength(pub) != (jsize)PUBLIC_KEY_SIZE) return JNI_FALSE;
    std::array<unsigned char, SIGNATURE_SIZE> s;
    std::array<unsigned char, 32> h;
    std::array<unsigned char, PUBLIC_KEY_SIZE> p;
    env->GetByteArrayRegion(sig, 0, SIGNATURE_SIZE, reinterpret_cast<jbyte*>(s.data()));
    env->GetByteArrayRegion(hash, 0, 32, reinterpret_cast<jbyte*>(h.data()));
    env->GetByteArrayRegion(pub, 0, PUBLIC_KEY_SIZE, reinterpret_cast<jbyte*>(p.data()));
    return Verify(s, h, p) ? JNI_TRUE : JNI_FALSE;
}

namespace {
using SlhPublic = std::array<unsigned char, slhdsa::PUBLIC_KEY_SIZE>;
using SlhSecret = std::array<unsigned char, slhdsa::SECRET_KEY_SIZE>;

bool SlhPair(JNIEnv* env, jbyteArray seed, SlhPublic& pub, SlhSecret& sec)
{
    // Signing is millions of SHA-256: use the instructions that the processor has for it.
    [[maybe_unused]] static const auto how{SHA256AutoDetect()};
    if (seed == nullptr || env->GetArrayLength(seed) != (jsize)slhdsa::SEED_SIZE) return false;
    std::array<unsigned char, slhdsa::SEED_SIZE> s;
    env->GetByteArrayRegion(seed, 0, s.size(), reinterpret_cast<jbyte*>(s.data()));
    bool ok = slhdsa::KeyPairFromSeed(s, pub, sec);
    std::memset(s.data(), 0, s.size());
    return ok;
}
} // namespace

extern "C" JNIEXPORT jbyteArray JNICALL Java_org_bitgem_wallet_Slhdsa_publicKey(JNIEnv* env, jclass, jbyteArray seed)
{
    SlhPublic pub;
    SlhSecret sec;
    bool ok = SlhPair(env, seed, pub, sec);
    std::memset(sec.data(), 0, sec.size());
    return ok ? Out(env, pub.data(), pub.size()) : nullptr;
}

/** Signs a 32-byte hash and checks the signature before giving it back. Null if anything fails. */
extern "C" JNIEXPORT jbyteArray JNICALL Java_org_bitgem_wallet_Slhdsa_sign(JNIEnv* env, jclass, jbyteArray seed, jbyteArray hash)
{
    if (hash == nullptr || env->GetArrayLength(hash) != 32) return nullptr;
    std::array<unsigned char, 32> h;
    env->GetByteArrayRegion(hash, 0, 32, reinterpret_cast<jbyte*>(h.data()));
    SlhPublic pub;
    SlhSecret sec;
    if (!SlhPair(env, seed, pub, sec)) { std::memset(sec.data(), 0, sec.size()); return nullptr; }
    std::array<unsigned char, slhdsa::RANDOM_SIZE> random;
    Random(random.data(), random.size());
    std::array<unsigned char, slhdsa::SIGNATURE_SIZE> sig;
    bool ok = slhdsa::Sign(sig, h, sec, random) && slhdsa::Verify(sig, h, pub);
    std::memset(sec.data(), 0, sec.size());
    return ok ? Out(env, sig.data(), sig.size()) : nullptr;
}
