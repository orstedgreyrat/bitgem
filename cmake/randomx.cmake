# Copyright (c) 2026-present The Bitgem developers
# Distributed under the MIT software license, see the accompanying
# file COPYING or https://opensource.org/license/mit/.

# RandomX 2.0.1 (BSD 3-Clause), https://github.com/tevador/RandomX
# One change: src/allocator.cpp asks Linux for large pages. The hashes are the same.
function(add_randomx subdir)
  set(BUILD_SHARED_LIBS OFF)
  # Its own minimum CMake version would otherwise ignore our MSVC runtime.
  set(CMAKE_POLICY_DEFAULT_CMP0091 NEW)
  add_subdirectory(${subdir} EXCLUDE_FROM_ALL)
endfunction()
add_randomx(randomx)
