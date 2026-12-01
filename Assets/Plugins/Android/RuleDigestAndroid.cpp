#include <cstdint>
#include <cstring>
#include <new>

// 规范字节由现有规则层生成。Android 端使用零 JNI 纯原生 C++ SHA-256 实现，句柄只持有本次摘要。
namespace {
constexpr std::uint32_t K[64] = {
    0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
    0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
    0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
    0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
    0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
    0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
    0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
    0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
};

inline std::uint32_t rotr(std::uint32_t value, int bits) {
    return (value >> bits) | (value << (32 - bits));
}

inline std::uint32_t loadBE32(const unsigned char* p) {
    return (static_cast<std::uint32_t>(p[0]) << 24) |
           (static_cast<std::uint32_t>(p[1]) << 16) |
           (static_cast<std::uint32_t>(p[2]) << 8) |
           static_cast<std::uint32_t>(p[3]);
}

inline void storeBE32(unsigned char* p, std::uint32_t value) {
    p[0] = static_cast<unsigned char>(value >> 24);
    p[1] = static_cast<unsigned char>(value >> 16);
    p[2] = static_cast<unsigned char>(value >> 8);
    p[3] = static_cast<unsigned char>(value);
}

struct Digest {
    std::uint32_t state[8];
    std::uint64_t totalBits;
    unsigned char buffer[64];
    int bufferUsed;

    void reset() {
        state[0] = 0x6a09e667u;
        state[1] = 0xbb67ae85u;
        state[2] = 0x3c6ef372u;
        state[3] = 0xa54ff53au;
        state[4] = 0x510e527fu;
        state[5] = 0x9b05688cu;
        state[6] = 0x1f83d9abu;
        state[7] = 0x5be0cd19u;
        totalBits = 0;
        bufferUsed = 0;
    }

    static void transform(std::uint32_t s[8], const unsigned char block[64]) {
        std::uint32_t w[64];
        for (int i = 0; i < 16; ++i) {
            w[i] = loadBE32(block + i * 4);
        }
        for (int i = 16; i < 64; ++i) {
            std::uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            std::uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        std::uint32_t a = s[0], b = s[1], c = s[2], d = s[3];
        std::uint32_t e = s[4], f = s[5], g = s[6], h = s[7];
        for (int i = 0; i < 64; ++i) {
            std::uint32_t S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            std::uint32_t ch = (e & f) ^ ((~e) & g);
            std::uint32_t temp1 = h + S1 + ch + K[i] + w[i];
            std::uint32_t S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            std::uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            std::uint32_t temp2 = S0 + maj;
            h = g; g = f; f = e; e = d + temp1;
            d = c; c = b; b = a; a = temp1 + temp2;
        }
        s[0] += a; s[1] += b; s[2] += c; s[3] += d;
        s[4] += e; s[5] += f; s[6] += g; s[7] += h;
    }

    void update(const unsigned char* data, int count) {
        if (count <= 0) return;
        totalBits += static_cast<std::uint64_t>(count) * 8u;
        int offset = 0;
        if (bufferUsed > 0) {
            int take = 64 - bufferUsed;
            if (count < take) take = count;
            std::memcpy(buffer + bufferUsed, data, static_cast<std::size_t>(take));
            bufferUsed += take;
            offset += take;
            if (bufferUsed == 64) {
                transform(state, buffer);
                bufferUsed = 0;
            }
        }
        while (offset + 64 <= count) {
            transform(state, data + offset);
            offset += 64;
        }
        int remaining = count - offset;
        if (remaining > 0) {
            std::memcpy(buffer, data + offset, static_cast<std::size_t>(remaining));
            bufferUsed = remaining;
        }
    }

    void finish(unsigned char* output) {
        std::uint32_t finalState[8];
        std::memcpy(finalState, state, sizeof(finalState));
        unsigned char pad[128];
        std::memset(pad, 0, sizeof(pad));
        if (bufferUsed > 0) std::memcpy(pad, buffer, static_cast<std::size_t>(bufferUsed));
        pad[bufferUsed] = 0x80u;
        int totalLen = (bufferUsed < 56) ? 64 : 128;
        std::uint64_t bits = totalBits;
        for (int i = 0; i < 8; ++i) {
            pad[totalLen - 1 - i] = static_cast<unsigned char>(bits & 0xffu);
            bits >>= 8;
        }
        transform(finalState, pad);
        if (totalLen == 128) transform(finalState, pad + 64);
        for (int i = 0; i < 8; ++i) storeBE32(output + i * 4, finalState[i]);
    }
};
}

extern "C" {
int YC_RuleDigest_AttachThread() {
    return 0;
}

void YC_RuleDigest_DetachThread() {
}

void* YC_RuleDigest_Create() {
    auto* digest = new (std::nothrow) Digest();
    if (digest) digest->reset();
    return digest;
}

int YC_RuleDigest_Update(Digest* digest, const unsigned char* data, int count) {
    if (!digest || count < 0 || (!data && count)) return 0;
    if (!count) return 1;
    digest->update(data, count);
    return 1;
}

int YC_RuleDigest_Finish(Digest* digest, unsigned char* output) {
    if (!digest || !output) return 0;
    digest->finish(output);
    return 1;
}

int YC_RuleDigest_Reset(Digest* digest) {
    if (!digest) return 0;
    digest->reset();
    return 1;
}

int YC_RuleDigest_Destroy(Digest* digest) {
    delete digest;
    return 1;
}

int YC_RuleDigest_BindVM(void* /*vm*/) {
    auto* digest = static_cast<Digest*>(YC_RuleDigest_Create());
    if (!digest) return 0;
    const unsigned char abc[] = {'a', 'b', 'c'};
    const unsigned char expectedAbc[] = {
        0xba,0x78,0x16,0xbf,0x8f,0x01,0xcf,0xea,0x41,0x41,0x40,0xde,0x5d,0xae,0x22,0x23,
        0xb0,0x03,0x61,0xa3,0x96,0x17,0x7a,0x9c,0xb4,0x10,0xff,0x61,0xf2,0x00,0x15,0xad};
    const unsigned char expectedEmpty[] = {
        0xe3,0xb0,0xc4,0x42,0x98,0xfc,0x1c,0x14,0x9a,0xfb,0xf4,0xc8,0x99,0x6f,0xb9,0x24,
        0x27,0xae,0x41,0xe4,0x64,0x9b,0x93,0x4c,0xa4,0x95,0x99,0x1b,0x78,0x52,0xb8,0x55};
    unsigned char actual[32];
    bool ok = YC_RuleDigest_Finish(digest, actual) && std::memcmp(actual, expectedEmpty, 32) == 0 &&
              YC_RuleDigest_Reset(digest) &&
              YC_RuleDigest_Update(digest, abc, 1) && YC_RuleDigest_Reset(digest) &&
              YC_RuleDigest_Update(digest, abc, 1) && YC_RuleDigest_Update(digest, abc + 1, 2) &&
              YC_RuleDigest_Finish(digest, actual) && std::memcmp(actual, expectedAbc, 32) == 0;
    YC_RuleDigest_Destroy(digest);
    return ok ? 1 : 0;
}
}
