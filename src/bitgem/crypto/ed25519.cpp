// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// The arithmetic follows TweetNaCl (public domain) by Daniel J. Bernstein, Bernard van Gastel,
// Wesley Janssen, Tanja Lange, Peter Schwabe and Sjaak Smetsers: short, and without branches or
// table lookups that depend on secrets. A number modulo 2^255-19 is 16 limbs of 16 bits.

#include <bitgem/crypto/ed25519.h>

#include <crypto/sha512.h>

#include <cstdint>
#include <cstring>

namespace {
using i64 = int64_t;
struct Fe { i64 v[16]; };
struct Point { Fe x, y, z, t; };

constexpr Fe ZERO{};
constexpr Fe ONE{{1}};
constexpr Fe D{{0x78a3, 0x1359, 0x4dca, 0x75eb, 0xd8ab, 0x4141, 0x0a4d, 0x0070, 0xe898, 0x7779, 0x4079, 0x8cc7, 0xfe73, 0x2b6f, 0x6cee, 0x5203}};
constexpr Fe D2{{0xf159, 0x26b2, 0x9b94, 0xebd6, 0xb156, 0x8283, 0x149a, 0x00e0, 0xd130, 0xeef3, 0x80f2, 0x198e, 0xfce7, 0x56df, 0xd9dc, 0x2406}};
constexpr Fe BASE_X{{0xd51a, 0x8f25, 0x2d60, 0xc956, 0xa7b2, 0x9525, 0xc760, 0x692c, 0xdc5c, 0xfdd6, 0xe231, 0xc0a4, 0x53fe, 0xcd6e, 0x36d3, 0x2169}};
constexpr Fe BASE_Y{{0x6658, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666}};
/** The square root of -1. */
constexpr Fe ROOT{{0xa0b0, 0x4a0e, 0x1b27, 0xc4ee, 0xe478, 0xad2f, 0x1806, 0x2f43, 0xd7a7, 0x3dfb, 0x0099, 0x2b4d, 0xdf0b, 0x4fc1, 0x2480, 0x2b83}};
/** The order of the base point. */
constexpr i64 L[32]{0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58, 0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10};

template <typename T>
void Wipe(T& secret)
{
    volatile auto* p = reinterpret_cast<volatile unsigned char*>(&secret);
    for (size_t i = 0; i < sizeof(T); ++i) p[i] = 0;
}

void Carry(Fe& o)
{
    for (int i = 0; i < 16; ++i) {
        o.v[i] += i64{1} << 16;
        const i64 c{o.v[i] >> 16};
        o.v[i < 15 ? i + 1 : 0] += i < 15 ? c - 1 : 38 * (c - 1);
        o.v[i] -= c << 16;
    }
}

/** Swap when b is 1. */
void Swap(Fe& p, Fe& q, i64 b)
{
    const i64 mask{~(b - 1)};
    for (int i = 0; i < 16; ++i) {
        const i64 t{mask & (p.v[i] ^ q.v[i])};
        p.v[i] ^= t;
        q.v[i] ^= t;
    }
}

Fe operator+(const Fe& a, const Fe& b) { Fe o; for (int i = 0; i < 16; ++i) o.v[i] = a.v[i] + b.v[i]; return o; }
Fe operator-(const Fe& a, const Fe& b) { Fe o; for (int i = 0; i < 16; ++i) o.v[i] = a.v[i] - b.v[i]; return o; }
Fe operator*(const Fe& a, const Fe& b)
{
    i64 t[31]{};
    for (int i = 0; i < 16; ++i) for (int j = 0; j < 16; ++j) t[i + j] += a.v[i] * b.v[j];
    for (int i = 0; i < 15; ++i) t[i] += 38 * t[i + 16];
    Fe o;
    for (int i = 0; i < 16; ++i) o.v[i] = t[i];
    Carry(o);
    Carry(o);
    return o;
}

void Pack(unsigned char* out32, const Fe& n)
{
    Fe t{n}, m;
    for (int i = 0; i < 3; ++i) Carry(t);
    for (int j = 0; j < 2; ++j) {
        m.v[0] = t.v[0] - 0xffed;
        for (int i = 1; i < 15; ++i) {
            m.v[i] = t.v[i] - 0xffff - ((m.v[i - 1] >> 16) & 1);
            m.v[i - 1] &= 0xffff;
        }
        m.v[15] = t.v[15] - 0x7fff - ((m.v[14] >> 16) & 1);
        const i64 below{(m.v[15] >> 16) & 1};
        m.v[14] &= 0xffff;
        Swap(t, m, 1 - below);
    }
    for (int i = 0; i < 16; ++i) {
        out32[2 * i] = t.v[i] & 0xff;
        out32[2 * i + 1] = (t.v[i] >> 8) & 0xff;
    }
}

Fe Unpack(const unsigned char* in32)
{
    Fe o;
    for (int i = 0; i < 16; ++i) o.v[i] = in32[2 * i] + (i64{in32[2 * i + 1]} << 8);
    o.v[15] &= 0x7fff;
    return o;
}

bool Equal(const Fe& a, const Fe& b)
{
    unsigned char c[32], d[32];
    Pack(c, a);
    Pack(d, b);
    return std::memcmp(c, d, 32) == 0;
}

int Parity(const Fe& a)
{
    unsigned char d[32];
    Pack(d, a);
    return d[0] & 1;
}

/** a^(p-2) */
Fe Invert(const Fe& a)
{
    Fe c{a};
    for (int i = 253; i >= 0; --i) {
        c = c * c;
        if (i != 2 && i != 4) c = c * a;
    }
    return c;
}

/** a^((p-5)/8) */
Fe Power2523(const Fe& a)
{
    Fe c{a};
    for (int i = 250; i >= 0; --i) {
        c = c * c;
        if (i != 1) c = c * a;
    }
    return c;
}

void Add(Point& p, const Point& q)
{
    const Fe a{(p.y - p.x) * (q.y - q.x)}, b{(p.x + p.y) * (q.x + q.y)}, c{p.t * q.t * D2};
    const Fe zz{p.z * q.z}, d{zz + zz};
    const Fe e{b - a}, f{d - c}, g{d + c}, h{b + a};
    p = {e * f, h * g, g * f, e * h};
}

void Swap(Point& p, Point& q, i64 b)
{
    Swap(p.x, q.x, b);
    Swap(p.y, q.y, b);
    Swap(p.z, q.z, b);
    Swap(p.t, q.t, b);
}

Point Multiply(Point q, const unsigned char* scalar32)
{
    Point p{ZERO, ONE, ONE, ZERO};
    for (int i = 255; i >= 0; --i) {
        const i64 b{(scalar32[i / 8] >> (i & 7)) & 1};
        Swap(p, q, b);
        Add(q, p);
        Add(p, Point{p});
        Swap(p, q, b);
    }
    Wipe(q);
    return p;
}

Point MultiplyBase(const unsigned char* scalar32) { return Multiply({BASE_X, BASE_Y, ONE, BASE_X * BASE_Y}, scalar32); }

void Pack(unsigned char* out32, const Point& p)
{
    const Fe z{Invert(p.z)};
    Pack(out32, p.y * z);
    out32[31] ^= Parity(p.x * z) << 7;
}

/** The point with the opposite sign, which is what checking a signature needs. */
bool UnpackNegative(Point& r, const unsigned char* in32)
{
    r.z = ONE;
    r.y = Unpack(in32);
    const Fe yy{r.y * r.y}, num{yy - ONE}, den{ONE + yy * D};
    const Fe den2{den * den}, den4{den2 * den2}, den6{den4 * den2};
    r.x = Power2523(den6 * num * den) * num * den * den * den;
    if (!Equal(r.x * r.x * den, num)) r.x = r.x * ROOT;
    if (!Equal(r.x * r.x * den, num)) return false;
    if (Parity(r.x) == (in32[31] >> 7)) r.x = ZERO - r.x;
    r.t = r.x * r.y;
    return true;
}

/** x modulo L. */
void Reduce(unsigned char* out32, i64 (&x)[64])
{
    for (int i = 63; i >= 32; --i) {
        i64 carry{0};
        int j{i - 32};
        for (; j < i - 12; ++j) {
            x[j] += carry - 16 * x[i] * L[j - (i - 32)];
            carry = (x[j] + 128) >> 8;
            x[j] -= carry << 8;
        }
        x[j] += carry;
        x[i] = 0;
    }
    i64 carry{0};
    const i64 top{x[31] >> 4};
    for (int j = 0; j < 32; ++j) {
        x[j] += carry - top * L[j];
        carry = x[j] >> 8;
        x[j] &= 255;
    }
    for (int j = 0; j < 32; ++j) x[j] -= carry * L[j];
    for (int i = 0; i < 32; ++i) {
        x[i + 1] += x[i] >> 8;
        out32[i] = x[i] & 255;
    }
}

void Reduce(unsigned char* out32, const unsigned char* hash64)
{
    i64 x[64];
    for (int i = 0; i < 64; ++i) x[i] = hash64[i];
    Reduce(out32, x);
    Wipe(x);
}

/** The secret number in the first half, and what the nonces are made from in the second. */
void Expand(unsigned char* out64, const unsigned char* seed32)
{
    CSHA512().Write(seed32, 32).Finalize(out64);
    out64[0] &= 248;
    out64[31] &= 127;
    out64[31] |= 64;
}

void Challenge(unsigned char* out32, const unsigned char* r32, const unsigned char* public32, const unsigned char* message, size_t size)
{
    unsigned char hash[64];
    CSHA512().Write(r32, 32).Write(public32, 32).Write(message, size).Finalize(hash);
    Reduce(out32, hash);
}
} // namespace

namespace ed25519 {
void PublicKey(unsigned char* public32, const unsigned char* seed32)
{
    unsigned char d[64];
    Expand(d, seed32);
    Pack(public32, MultiplyBase(d));
    Wipe(d);
}

void Sign(unsigned char* signature64, const unsigned char* message, size_t size, const unsigned char* seed32)
{
    unsigned char d[64], pub[32], hash[64], r[32], h[32];
    Expand(d, seed32);
    Pack(pub, MultiplyBase(d));
    CSHA512().Write(d + 32, 32).Write(message, size).Finalize(hash);
    Reduce(r, hash);
    unsigned char point[32];
    Pack(point, MultiplyBase(r));
    Challenge(h, point, pub, message, size);
    i64 x[64]{};
    for (int i = 0; i < 32; ++i) x[i] = r[i];
    for (int i = 0; i < 32; ++i) for (int j = 0; j < 32; ++j) x[i + j] += h[i] * i64{d[j]};
    std::memcpy(signature64, point, 32);
    Reduce(signature64 + 32, x);
    Wipe(d);
    Wipe(hash);
    Wipe(r);
    Wipe(x);
}

bool Verify(const unsigned char* signature64, const unsigned char* message, size_t size, const unsigned char* public32)
{
    // s must be below L, or the same signature could be written in more than one way.
    int i{31};
    while (i >= 0 && signature64[32 + i] == L[i]) --i;
    if (i < 0 || signature64[32 + i] > L[i]) return false;
    Point a;
    if (!UnpackNegative(a, public32)) return false;
    unsigned char h[32], r[32];
    Challenge(h, signature64, public32, message, size);
    Point p{Multiply(a, h)};
    Add(p, MultiplyBase(signature64 + 32));
    Pack(r, p);
    return std::memcmp(r, signature64, 32) == 0;
}

bool IsOnCurve(const unsigned char* public32)
{
    Point p;
    return UnpackNegative(p, public32);
}
} // namespace ed25519
