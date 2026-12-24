# The mining engine bitgem-miner for Android phones (arm64-v8a), built with the Android NDK.
# It is the same program as on the PC (src/bitgem/mining/miner_main.cpp) with only the few parts of
# the node it needs. Android only lets apps run programs from their library folder, so it is
# named libbitgem_miner.so and packed with the app; the app starts it and talks to it by lines.
cmake_minimum_required(VERSION 3.22)
project(bitgem_miner_android CXX C ASM)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(GEM ${CMAKE_CURRENT_LIST_DIR}/../../src)
# Like the node: assertions stay on in release builds.
set(CMAKE_CXX_FLAGS_RELEASE "-O3")
set(CMAKE_C_FLAGS_RELEASE "-O3")

set(ARCH_ID aarch64)
add_subdirectory(${GEM}/randomx ${CMAKE_BINARY_DIR}/randomx EXCLUDE_FROM_ALL)

add_executable(bitgem_miner
  ${GEM}/bitgem/mining/miner_main.cpp
  ${GEM}/bitgem/mining/pow_randomx.cpp
  ${GEM}/uint256.cpp
  ${GEM}/arith_uint256.cpp
  ${GEM}/util/strencodings.cpp
  ${GEM}/util/string.cpp
  ${GEM}/primitives/block.cpp
  ${GEM}/primitives/transaction.cpp
  ${GEM}/script/script.cpp
  ${GEM}/hash.cpp
  ${GEM}/crypto/sha256.cpp
  ${GEM}/crypto/ripemd160.cpp
  ${GEM}/crypto/hex_base.cpp
)
target_include_directories(bitgem_miner PRIVATE ${GEM} ${CMAKE_CURRENT_LIST_DIR}/config)
# Say() passes its literal formats on; the NDK's -Werror=format-security cannot see that.
target_compile_options(bitgem_miner PRIVATE -Wno-format-security)
target_link_libraries(bitgem_miner PRIVATE randomx)
set_target_properties(bitgem_miner PROPERTIES OUTPUT_NAME bitgem_miner PREFIX lib SUFFIX .so)
