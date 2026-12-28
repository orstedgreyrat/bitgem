// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// The part of OpenSSL's internal and public interface that its SLH-DSA code uses, and nothing more.

#ifndef BITGEM_OPENSSL_SHIM_H
#define BITGEM_OPENSSL_SHIM_H

#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#ifdef __cplusplus
extern "C" {
#endif

#define __owur
#define ossl_inline inline
#define ossl_unused

/* Types that are only passed around. */
typedef struct ossl_lib_ctx_st OSSL_LIB_CTX;
typedef struct bio_st BIO;

/* Hashing: SHA-256 is the only one, so a digest or a MAC needs no name. */
typedef struct shim_md_st EVP_MD;
typedef struct shim_mac_st EVP_MAC;
typedef struct shim_md_ctx_st EVP_MD_CTX;
typedef struct shim_mac_ctx_st EVP_MAC_CTX;
typedef struct ossl_param_st { const char* key; } OSSL_PARAM;
int EVP_DigestInit_ex2(EVP_MD_CTX* ctx, const EVP_MD* md, const OSSL_PARAM* params);
int EVP_DigestUpdate(EVP_MD_CTX* ctx, const void* data, size_t len);
int EVP_DigestFinal_ex(EVP_MD_CTX* ctx, unsigned char* out, unsigned int* len);
/* For the SHAKE parameter sets, which Bitgem does not use. It always fails. */
int EVP_DigestFinalXOF(EVP_MD_CTX* ctx, unsigned char* out, size_t len);
int EVP_MD_get_size(const EVP_MD* md);
const char* EVP_MD_get0_name(const EVP_MD* md);
int EVP_MAC_init(EVP_MAC_CTX* ctx, const unsigned char* key, size_t len, const OSSL_PARAM* params);
int EVP_MAC_update(EVP_MAC_CTX* ctx, const unsigned char* data, size_t len);
int EVP_MAC_final(EVP_MAC_CTX* ctx, unsigned char* out, size_t* len, size_t size);
/* 0 when it worked, as in OpenSSL. */
int PKCS1_MGF1(unsigned char* mask, long len, const unsigned char* seed, long seed_len, const EVP_MD* md);
#define OSSL_MAC_PARAM_DIGEST "digest"
#define OSSL_MAC_PARAM_PROPERTIES "properties"
static inline OSSL_PARAM OSSL_PARAM_construct_utf8_string(const char* key, char* buf, size_t size) { OSSL_PARAM p; (void)buf; (void)size; p.key = key; return p; }
static inline OSSL_PARAM OSSL_PARAM_construct_end(void) { OSSL_PARAM p; p.key = NULL; return p; }

/* Memory. */
void OPENSSL_cleanse(void* p, size_t len);
#define OPENSSL_zalloc(n) calloc(1, (n))
#define OPENSSL_free(p) free(p)
static inline void OPENSSL_clear_free(void* p, size_t len) { if (p != NULL) { OPENSSL_cleanse(p, len); free(p); } }

/* Errors are only returned, not described. */
#define ERR_raise(lib, reason) ((void)0)
#define ERR_raise_data(...) ((void)0)

/* The numbers of the parameter sets are not used. */
enum {
    NID_SLH_DSA_SHA2_128s = 1, NID_SLH_DSA_SHAKE_128s, NID_SLH_DSA_SHA2_128f, NID_SLH_DSA_SHAKE_128f,
    NID_SLH_DSA_SHA2_192s, NID_SLH_DSA_SHAKE_192s, NID_SLH_DSA_SHA2_192f, NID_SLH_DSA_SHAKE_192f,
    NID_SLH_DSA_SHA2_256s, NID_SLH_DSA_SHAKE_256s, NID_SLH_DSA_SHA2_256f, NID_SLH_DSA_SHAKE_256f
};

/* Bytes, the highest first. */
static inline unsigned char* OPENSSL_store_u32_be(unsigned char* out, uint32_t v)
{
    for (int i = 0; i < 4; ++i) out[i] = (unsigned char)(v >> (24 - 8 * i));
    return out + 4;
}
static inline unsigned char* OPENSSL_store_u64_be(unsigned char* out, uint64_t v)
{
    for (int i = 0; i < 8; ++i) out[i] = (unsigned char)(v >> (56 - 8 * i));
    return out + 8;
}
static inline const unsigned char* OPENSSL_load_u64_be(uint64_t* v, const unsigned char* in)
{
    *v = 0;
    for (int i = 0; i < 8; ++i) *v = *v << 8 | in[i];
    return in + 8;
}

/* Reading from a buffer. */
typedef struct { const unsigned char* curr; size_t remaining; } PACKET;
static inline int PACKET_buf_init(PACKET* p, const unsigned char* buf, size_t len) { p->curr = buf; p->remaining = len; return 1; }
static inline size_t PACKET_remaining(const PACKET* p) { return p->remaining; }
static inline int PACKET_get_bytes(PACKET* p, const unsigned char** data, size_t len)
{
    if (p->remaining < len) return 0;
    *data = p->curr;
    p->curr += len;
    p->remaining -= len;
    return 1;
}

/* Writing to a buffer of a fixed size. */
typedef struct { unsigned char* buf; size_t written, size; } WPACKET;
static inline int WPACKET_init_static_len(WPACKET* p, unsigned char* buf, size_t len, size_t lenbytes) { (void)lenbytes; p->buf = buf; p->written = 0; p->size = len; return 1; }
static inline int WPACKET_allocate_bytes(WPACKET* p, size_t len, unsigned char** at)
{
    if (p->size - p->written < len) return 0;
    if (at != NULL) *at = p->buf + p->written;
    p->written += len;
    return 1;
}
static inline int WPACKET_memcpy(WPACKET* p, const void* src, size_t len)
{
    unsigned char* at;
    if (len == 0) return 1;
    if (!WPACKET_allocate_bytes(p, len, &at)) return 0;
    memcpy(at, src, len);
    return 1;
}
static inline int WPACKET_put_bytes_u8(WPACKET* p, unsigned int v) { unsigned char b = (unsigned char)v; return WPACKET_memcpy(p, &b, 1); }
static inline unsigned char* WPACKET_get_curr(WPACKET* p) { return p->buf + p->written; }
static inline int WPACKET_get_total_written(WPACKET* p, size_t* written) { *written = p->written; return 1; }
static inline int WPACKET_finish(WPACKET* p) { (void)p; return 1; }
static inline void WPACKET_cleanup(WPACKET* p) { (void)p; }

#ifdef __cplusplus
}
#endif

#endif // BITGEM_OPENSSL_SHIM_H
