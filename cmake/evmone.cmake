# Copyright (c) 2026-present The Bitgem developers
# Distributed under the MIT software license, see the accompanying
# file COPYING or https://opensource.org/license/mit/.

# evmone 0.26.0 (Apache-2.0), https://github.com/ethereum/evmone, commit ec94617,
# with the EVMC 12 headers it carries, and intx 0.16.0 (Apache-2.0),
# https://github.com/chfast/intx, commit 6d7ecb4. Both unchanged; their LICENSE
# files are in src/evmone and src/intx.
# Only the interpreter and Keccak are built. Ethereum's precompiled contracts
# (and the blst library they need) are not: Bitgem's node answers calls to
# those addresses itself (docs/CONTRACTS.md of the Bitgem design, section 4).
set(evmone_dir ${CMAKE_CURRENT_SOURCE_DIR}/evmone)
add_library(evmone STATIC EXCLUDE_FROM_ALL
  ${evmone_dir}/lib/evmone/advanced_analysis.cpp
  ${evmone_dir}/lib/evmone/advanced_execution.cpp
  ${evmone_dir}/lib/evmone/advanced_instructions.cpp
  ${evmone_dir}/lib/evmone/baseline_analysis.cpp
  ${evmone_dir}/lib/evmone/baseline_execution.cpp
  ${evmone_dir}/lib/evmone/baseline_instruction_table.cpp
  ${evmone_dir}/lib/evmone/create_address.cpp
  ${evmone_dir}/lib/evmone/delegation.cpp
  ${evmone_dir}/lib/evmone/instructions_calls.cpp
  ${evmone_dir}/lib/evmone/instructions_storage.cpp
  ${evmone_dir}/lib/evmone/tracing.cpp
  ${evmone_dir}/lib/evmone/vm.cpp
  ${evmone_dir}/lib/evmone_precompiles/keccak.cpp
)
target_include_directories(evmone SYSTEM PUBLIC
  ${evmone_dir}/include
  ${evmone_dir}/evmc/include
  ${evmone_dir}/lib
  ${CMAKE_CURRENT_SOURCE_DIR}/intx/include
)
set_source_files_properties(${evmone_dir}/lib/evmone/vm.cpp PROPERTIES COMPILE_DEFINITIONS PROJECT_VERSION="0.26.0")
target_compile_features(evmone PUBLIC cxx_std_20)
if(MSVC)
  # Nested EVM calls need about 2.6 KB of stack each; the 1 MB default of Windows is too small.
  target_link_options(evmone INTERFACE /STACK:8388608)
  target_compile_options(evmone PRIVATE /W0)
else()
  target_compile_options(evmone PRIVATE -w)
endif()
set_target_properties(evmone PROPERTIES POSITION_INDEPENDENT_CODE ON)
