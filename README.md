# Bitgem (GEM)

The node, the miner, the wallet and the explorer of Bitgem, a coin that is mined with an ordinary CPU.

The main network started on 24 December 2026. Bitgem is new, and nobody outside the project has reviewed this code yet.

- Whitepaper: [whitepaper/bitgem.pdf](whitepaper/bitgem.pdf)
- Website: https://bitgem.org
- Finished programs: https://github.com/orstedgreyrat/bitgem/releases

## What is different from Bitcoin Core

The node is made from Bitcoin Core 32.2. The first commit here holds that version, the next ones what Bitgem changes.

- Signatures with ML-DSA-44 (`src/mldsa-native`), which is made to resist quantum computers
- Vault addresses (gem2z...) from block 1,500 on, which also need a signature with SLH-DSA-SHA2-128s (`src/openssl-slhdsa`)
- Mining with RandomX (`src/randomx`)
- At most 44 million GEM, and a block about every 5 minutes
- Validators, who lock GEM and make blocks final (`src/bitgem/finality`)
- Contracts for the EVM (`src/evmone`), in development

## Folders

| Folder | Content |
|---|---|
| `src` | The node. Most code of Bitgem itself is in `src/bitgem` |
| `wallet-app` | The apps in C#: `App` is the wallet for Windows, `Miner` and `MinerLinux` the miner with a window, `MinerCli` the miner for the command line and for servers, `Validator`, `Explorer`, and `Core`, which all of them share |
| `android` | Wallet and miner for Android |
| `whitepaper` | The whitepaper |

## Build the node on Linux

Ubuntu 24.04 or newer:

    sudo apt install build-essential cmake pkg-config libboost-dev libsqlite3-dev libevent-dev
    cmake -S . -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_GUI=OFF -DWITH_ZMQ=OFF -DBUILD_TESTS=OFF -DBUILD_BENCH=OFF -DBUILD_FUZZ_BINARY=OFF -DENABLE_EXTERNAL_SIGNER=OFF -DENABLE_IPC=OFF
    cmake --build build --parallel --target bitcoind bitcoin-cli bitgem_miner bitgem_keys

The programs `bitgemd`, `bitgem-cli` and `bitgem-miner` are then in `build/bin`. To join the main network:

    build/bin/bitgemd

It finds the first node by itself. `-chain=test -addnode=testnet.bitgem.org` joins the test network, whose coins have no value.

## Build the apps

With the .NET 10 SDK, for example `dotnet build wallet-app/Miner -c Release` on Windows or `dotnet build wallet-app/MinerLinux -c Release` on Linux.

## Licence

MIT, see `COPYING`. The folders `src/randomx`, `src/evmone`, `src/intx`, `src/mldsa-native` and `src/openssl-slhdsa` have their own licence files.
