# The keys of Bitgem Wallet for Android (arm64-v8a), built with the Android NDK: ML-DSA-44 from the same
# code as the node (src/bitgem/crypto/mldsa.cpp and mldsa-native), reached from Kotlin through keys_jni.cpp.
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

add_library(bitgem_keys SHARED keys_jni.cpp ${GEM}/bitgem/crypto/mldsa.cpp)
target_include_directories(bitgem_keys PRIVATE ${GEM})
target_link_libraries(bitgem_keys PRIVATE mldsa_native)
set_target_properties(bitgem_keys PROPERTIES OUTPUT_NAME bitgem_keys)
