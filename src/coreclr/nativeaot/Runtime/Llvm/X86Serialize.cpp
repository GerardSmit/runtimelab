// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include <minipal/cpufeatures.h>
#include <immintrin.h>

// Keep the optional instruction out of the CPU probe and the baseline runtime.
// Older Clang and GCC toolchains may lack the intrinsic, including on macOS.
#if (defined(_MSC_VER) && !defined(__clang__)) || __has_include(<serializeintrin.h>)
#define HAVE_X86_SERIALIZE
#if defined(__clang__) || defined(__GNUC__)
__attribute__((target("serialize")))
#endif
static void Serialize()
{
    _serialize();
}
#endif

FCIMPL0(FC_BOOL_RET, RhpIsX86SerializeSupported)
{
#ifdef HAVE_X86_SERIALIZE
    FC_RETURN_BOOL((minipal_getcpufeatures() & XArchIntrinsicConstants_X86Serialize) != 0);
#else
    FC_RETURN_BOOL(false);
#endif
}
FCIMPLEND

FCIMPL0(void, RhpX86Serialize)
{
#ifdef HAVE_X86_SERIALIZE
    // The managed entry point checks the cached CPU feature before calling.
    Serialize();
#endif
}
FCIMPLEND
