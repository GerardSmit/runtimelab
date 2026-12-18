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

#endif

#if defined(HOST_AMD64)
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
