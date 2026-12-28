# SLH-DSA from OpenSSL

The SLH-DSA (FIPS 205) code of OpenSSL 3.5.10, unchanged. Bitgem uses SLH-DSA-SHA2-128s only, for vault addresses (docs/VAULT.md).

- Source: https://github.com/openssl/openssl/releases/tag/openssl-3.5.10
- SHA256 of openssl-3.5.10.tar.gz: 809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03
- `slh_dsa/` is from `crypto/slh_dsa/`, `crypto/slh_dsa.h` from `include/crypto/`.
- License: Apache License 2.0, LICENSE.txt.

Left out: `slh_dsa_key.c` and `slh_dsa_hash_ctx.c`, which look up algorithms and handle key files. The few functions of OpenSSL
that this code calls are in `shim/`, written for Bitgem, over the SHA-256 of the node. To update: replace the files and run `vault_tests`.
