# Copyright (c) 2026-present The Bitgem developers
# Distributed under the MIT software license, see the accompanying
# file COPYING or https://opensource.org/license/mit/.

# mldsa-native 2.1.0 (Apache-2.0 OR ISC OR MIT), unchanged,
# https://github.com/pq-code-package/mldsa-native
# ML-DSA-44 only, portable C. Bitgem supplies the randomness for signing, so the
# library needs no random number generator of its own.
enable_language(C)
add_library(mldsa_native STATIC EXCLUDE_FROM_ALL
  ${CMAKE_CURRENT_SOURCE_DIR}/mldsa-native/mldsa/mldsa_native.c
)
target_compile_definitions(mldsa_native
  PUBLIC
    MLD_CONFIG_PARAMETER_SET=44
    MLD_CONFIG_NAMESPACE_PREFIX=bitgem_mldsa44
    MLD_CONFIG_NO_RANDOMIZED_API
)
target_include_directories(mldsa_native PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/mldsa-native/mldsa)
set_target_properties(mldsa_native PROPERTIES POSITION_INDEPENDENT_CODE ON)
