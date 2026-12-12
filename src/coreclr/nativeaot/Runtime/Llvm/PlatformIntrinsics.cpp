// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"

// Keep optional instructions confined to these helpers. The managed entry
// points always test the cached support flag before calling them.
#if defined(__clang__) || defined(__GNUC__)
#define CPU_FEATURE(name) __attribute__((target(name)))
#else
#define CPU_FEATURE(name)
#endif

#if defined(HOST_AMD64) || defined(HOST_X86)
#include <minipal/cpuid.h>
#include <immintrin.h>

FCIMPL3(void, RhpX86CpuId, int* info, int functionId, int subFunctionId)
{
    __cpuidex(info, functionId, subFunctionId);
}
FCIMPLEND

FCIMPL0(void, RhpX86Pause)
{
    _mm_pause();
}
FCIMPLEND

FCIMPL1(CPU_FEATURE("lzcnt") uint32_t, RhpLeadingZeroCount32, uint32_t value)
{
    return _lzcnt_u32(value);
}
FCIMPLEND

FCIMPL3(CPU_FEATURE("sse4.2") uint32_t, RhpSse42Crc32, uint32_t crc, uint32_t data, int size)
{
    switch (size)
    {
        case 1: return _mm_crc32_u8(crc, static_cast<uint8_t>(data));
        case 2: return _mm_crc32_u16(crc, static_cast<uint16_t>(data));
        default: return _mm_crc32_u32(crc, data);
    }
}
FCIMPLEND

// Use unaligned accesses because managed Vector128 storage can be byte-aligned.
FCIMPL4(CPU_FEATURE("aes,sse2") void, RhpX86Aes, __m128i* state, const __m128i* roundKey, int operation, int control)
{
    __m128i value = _mm_loadu_si128(state);
    __m128i key = _mm_loadu_si128(roundKey);
    // Matches Aes.Operation in Crypto.Llvm.cs.
    switch (operation)
    {
        case 0: value = _mm_aesenc_si128(value, key); break;
        case 1: value = _mm_aesenclast_si128(value, key); break;
        case 2: value = _mm_aesdec_si128(value, key); break;
        case 3: value = _mm_aesdeclast_si128(value, key); break;
        case 4: value = _mm_aesimc_si128(value); break;
        case 5:
            // AESKEYGENASSIST takes an immediate. Apply a variable round constant
            // after the instruction to the two rotated words.
            value = _mm_xor_si128(_mm_aeskeygenassist_si128(value, 0), _mm_set_epi32(control, 0, control, 0));
            break;
    }
    _mm_storeu_si128(state, value);
}
FCIMPLEND

FCIMPL3(CPU_FEATURE("pclmul,sse2") void, RhpX86CarrylessMultiply, __m128i* left, const __m128i* right, int control)
{
    __m128i a = _mm_loadu_si128(left);
    __m128i b = _mm_loadu_si128(right);
    switch (control & 0x11)
    {
        case 0x00: a = _mm_clmulepi64_si128(a, b, 0x00); break;
        case 0x01: a = _mm_clmulepi64_si128(a, b, 0x01); break;
        case 0x10: a = _mm_clmulepi64_si128(a, b, 0x10); break;
        case 0x11: a = _mm_clmulepi64_si128(a, b, 0x11); break;
    }
    _mm_storeu_si128(left, a);
}
FCIMPLEND

#ifdef HOST_AMD64
FCIMPL2(CPU_FEATURE("sse4.2") uint64_t, RhpSse42Crc32X64, uint64_t crc, uint64_t data)
{
    return _mm_crc32_u64(crc, data);
}
FCIMPLEND

FCIMPL1(CPU_FEATURE("lzcnt") uint64_t, RhpLeadingZeroCount64, uint64_t value)
{
    return _lzcnt_u64(value);
}
FCIMPLEND

FCIMPL4(uint64_t, RhpX86Divide, uint64_t lower, uint64_t upper, uint64_t divisor, uint64_t* remainder)
{
#if defined(_MSC_VER) && !defined(__clang__)
    return _udiv128(upper, lower, divisor, remainder);
#else
    // The managed caller has checked divisor != 0 and upper < divisor.
    // A generic unsigned __int128 division could need an additional compiler-rt libcall.
    uint64_t quotient;
    __asm__("divq %4" : "=a"(quotient), "=d"(*remainder) : "a"(lower), "d"(upper), "rm"(divisor) : "cc");
    return quotient;
#endif
}
FCIMPLEND
#endif

#elif defined(HOST_ARM64)

#include <minipal/cpufeatures.h>
#ifdef _MSC_VER
#include <intrin.h>
#include <arm64intr.h>
#endif
#if defined(_MSC_VER) && !defined(__clang__)
#include <arm64_neon.h>
#else
#include <arm_acle.h>
#include <arm_neon.h>
#endif

FCIMPL0(FC_BOOL_RET, RhpIsArmCrc32Supported)
{
    FC_RETURN_BOOL((minipal_getcpufeatures() & ARM64IntrinsicConstants_Crc32) != 0);
}
FCIMPLEND

FCIMPL4(CPU_FEATURE("+crc") uint32_t, RhpArmCrc32, uint32_t crc, uint64_t data, int size, int castagnoli)
{
    switch (size)
    {
        case 1:
            return castagnoli ? __crc32cb(crc, static_cast<uint8_t>(data)) : __crc32b(crc, static_cast<uint8_t>(data));
        case 2:
            return castagnoli ? __crc32ch(crc, static_cast<uint16_t>(data)) : __crc32h(crc, static_cast<uint16_t>(data));
        case 4:
            return castagnoli ? __crc32cw(crc, static_cast<uint32_t>(data)) : __crc32w(crc, static_cast<uint32_t>(data));
        default:
            return castagnoli ? __crc32cd(crc, data) : __crc32d(crc, data);
    }
}
FCIMPLEND

FCIMPL0(FC_BOOL_RET, RhpIsArmSha256Supported)
{
    FC_RETURN_BOOL((minipal_getcpufeatures() & ARM64IntrinsicConstants_Sha256) != 0);
}
FCIMPLEND

FCIMPL4(CPU_FEATURE("+crypto") void, RhpArmSha256, uint32_t* state, const uint32_t* b, const uint32_t* c, int operation)
{
    uint32x4_t value = vld1q_u32(state);
    uint32x4_t source = vld1q_u32(b);
    // Matches Sha256.Operation in Sha256.Llvm.cs.
    switch (operation)
    {
        case 0: value = vsha256hq_u32(value, source, vld1q_u32(c)); break;
        case 1: value = vsha256h2q_u32(value, source, vld1q_u32(c)); break;
        case 2: value = vsha256su0q_u32(value, source); break;
        case 3: value = vsha256su1q_u32(value, source, vld1q_u32(c)); break;
    }
    vst1q_u32(state, value);
}
FCIMPLEND

FCIMPL0(void, RhpArmYield)
{
#ifdef _MSC_VER
    __yield();
#else
    __asm__ volatile ("yield");
#endif
}
FCIMPLEND

FCIMPL1(uint32_t, RhpArmReverseBits32, uint32_t value)
{
#ifdef _MSC_VER
    return __rbit(value);
#else
    __asm__("rbit %w0, %w1" : "=r"(value) : "r"(value));
    return value;
#endif
}
FCIMPLEND

FCIMPL1(uint64_t, RhpArmReverseBits64, uint64_t value)
{
#ifdef _MSC_VER
    return __rbitll(value);
#else
    __asm__("rbit %0, %1" : "=r"(value) : "r"(value));
    return value;
#endif
}
FCIMPLEND

#endif

#if defined(HOST_AMD64) || defined(HOST_ARM64)
FCIMPL2(uint64_t, RhpMultiplyHigh, uint64_t left, uint64_t right)
{
#ifdef _MSC_VER
    return __umulh(left, right);
#else
    return (static_cast<unsigned __int128>(left) * right) >> 64;
#endif
}
FCIMPLEND

FCIMPL2(int64_t, RhpMultiplyHighSigned, int64_t left, int64_t right)
{
#ifdef _MSC_VER
    return __mulh(left, right);
#else
    return (static_cast<__int128>(left) * right) >> 64;
#endif
}
FCIMPLEND
#endif
