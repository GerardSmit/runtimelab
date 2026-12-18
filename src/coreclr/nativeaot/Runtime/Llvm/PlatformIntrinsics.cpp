// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"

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

#ifdef HOST_AMD64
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

#ifdef _MSC_VER
#include <intrin.h>
#include <arm64intr.h>
#endif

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
