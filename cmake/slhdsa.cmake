# Copyright (c) 2026-present The Bitgem developers
# Distributed under the MIT software license, see the accompanying
# file COPYING or https://opensource.org/license/mit/.

# The SLH-DSA code of OpenSSL 3.5.10 (Apache License 2.0), unchanged; see src/openssl-slhdsa/README.md.
# Only SLH-DSA-SHA2-128s is used. The hash functions it calls are in bitgem/crypto/slhdsa.cpp.
enable_language(C)
set(slhdsa_dir ${CMAKE_CURRENT_SOURCE_DIR}/openssl-slhdsa)
add_library(openssl_slhdsa STATIC EXCLUDE_FROM_ALL
  ${slhdsa_dir}/slh_dsa/slh_adrs.c
  ${slhdsa_dir}/slh_dsa/slh_dsa.c
  ${slhdsa_dir}/slh_dsa/slh_fors.c
  ${slhdsa_dir}/slh_dsa/slh_hash.c
  ${slhdsa_dir}/slh_dsa/slh_hypertree.c
  ${slhdsa_dir}/slh_dsa/slh_params.c
  ${slhdsa_dir}/slh_dsa/slh_wots.c
  ${slhdsa_dir}/slh_dsa/slh_xmss.c
)
target_include_directories(openssl_slhdsa PUBLIC ${slhdsa_dir}/shim ${slhdsa_dir}/slh_dsa ${slhdsa_dir})
set_target_properties(openssl_slhdsa PROPERTIES POSITION_INDEPENDENT_CODE ON C_STANDARD 11 C_VISIBILITY_PRESET hidden)
