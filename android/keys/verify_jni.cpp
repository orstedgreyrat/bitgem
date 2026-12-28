// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// Checks ML-DSA-44 signatures for Bitgem Miner on Android: org.bitgem.miner.Mldsa. The miner has no secret keys.

#include <bitgem/crypto/mldsa.h>

#include <jni.h>

#include <array>

using namespace mldsa44;

extern "C" JNIEXPORT jboolean JNICALL Java_org_bitgem_miner_Mldsa_verify(JNIEnv* env, jclass, jbyteArray sig, jbyteArray hash, jbyteArray pub)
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
