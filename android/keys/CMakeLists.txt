# The keys of Bitgem Wallet for Android (arm64-v8a), built with the Android NDK: ML-DSA-44, and SLH-DSA for vaults, from the
# same code as the node (src/bitgem/crypto, mldsa-native and openssl-slhdsa), reached from Kotlin through keys_jni.cpp.
cmake_minimum_required(VERSION 3.22)
project(bitgem_keys_android CXX C)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(GEM ${CMAKE_CURRENT_LIST_DIR}/../../src)
set(CMAKE_CXX_FLAGS_RELEASE "-O3")
set(CMAKE_C_FLAGS_RELEASE "-O3")

add_library(mldsa_native STATIC ${GEM}/mldsa-native/mldsa/mldsa_native.c)
target_compile_definitions(mldsa_native PUBLIC MLD_CONFIG_PARAMETER_SET=44 MLD_CONFIG_NAMESPACE_PREFIX=bitgem_mldsa44 MLD_CONFIG_NO_RANDOMIZED_API)
target_include_directories(mldsa_native PUBLIC ${GEM}/mldsa-native/mldsa)
set_target_properties(mldsa_native PROPERTIES POSITION_INDEPENDENT_CODE ON)

set(SLH ${GEM}/openssl-slhdsa)
add_library(openssl_slhdsa STATIC ${SLH}/slh_dsa/slh_adrs.c ${SLH}/slh_dsa/slh_dsa.c ${SLH}/slh_dsa/slh_fors.c ${SLH}/slh_dsa/slh_hash.c
  ${SLH}/slh_dsa/slh_hypertree.c ${SLH}/slh_dsa/slh_params.c ${SLH}/slh_dsa/slh_wots.c ${SLH}/slh_dsa/slh_xmss.c)
target_include_directories(openssl_slhdsa PUBLIC ${SLH}/shim ${SLH}/slh_dsa ${SLH})
set_target_properties(openssl_slhdsa PROPERTIES POSITION_INDEPENDENT_CODE ON C_VISIBILITY_PRESET hidden)

# SHA-256 with the instructions of the processor, where it has them (nearly every phone).
set_source_files_properties(${GEM}/crypto/sha256_arm_shani.cpp PROPERTIES COMPILE_OPTIONS -march=armv8-a+crypto)
add_library(bitgem_keys SHARED keys_jni.cpp ${GEM}/bitgem/crypto/mldsa.cpp ${GEM}/bitgem/crypto/slhdsa.cpp
  ${GEM}/crypto/sha256.cpp ${GEM}/crypto/sha256_arm_shani.cpp ${GEM}/crypto/hmac_sha256.cpp ${GEM}/support/cleanse.cpp)
target_compile_definitions(bitgem_keys PRIVATE ENABLE_ARM_SHANI)
target_include_directories(bitgem_keys PRIVATE ${GEM})
target_link_libraries(bitgem_keys PRIVATE mldsa_native openssl_slhdsa)
set_target_properties(bitgem_keys PROPERTIES OUTPUT_NAME bitgem_keys)

# Bitgem Miner only checks signatures: those of validators under what they say about their pools.
add_library(bitgem_verify SHARED verify_jni.cpp ${GEM}/bitgem/crypto/mldsa.cpp)
target_include_directories(bitgem_verify PRIVATE ${GEM})
target_link_libraries(bitgem_verify PRIVATE mldsa_native)
