// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <string.h>

class Object;

#include "daccess.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include "CommonMacros.inl"
#include "GCMemoryHelpers.inl"
#include "volatile.h"

#include "VirtualUnwind.h"

// Publish the object: on weakly ordered targets, and on threaded WASM, whose host can be one, its
// initialization must be visible to any thread that observes the reference. Keep in sync with
// "RuntimeHelpers::barrier" in "llvminline.cpp".
FORCEINLINE void StoreObjectReference(Object** dst, Object* ref)
{
#if defined(FEATURE_LLVM_WEAK_ORDERING) || defined(FEATURE_WASM_MANAGED_THREADS)
    VolatileStore(dst, ref);
#else
    *dst = ref;
#endif
}

FCIMPL_NO_SS(void, RhpAssignRef, Object** dst, Object* ref)
{
    // Note: the caller (codegen) is responsible for null checking.
    StoreObjectReference(dst, ref);
    InlineWriteBarrier(dst, ref);
}
FCIMPLEND

FCIMPL_NO_SS(void, RhpCheckedAssignRef, Object** dst, Object* ref)
{
    // Note: the caller (codegen) is responsible for null checking.
#ifdef FEATURE_LLVM_WEAK_ORDERING
    // A destination outside the GC heap, usually the stack, needs no ordering. Keep in sync with
    // "RuntimeHelpers::barrier" in "llvminline.cpp".
    if (((uint8_t*)dst < g_lowest_address) || ((uint8_t*)dst >= g_highest_address))
    {
        *dst = ref;
        return;
    }
    StoreObjectReference(dst, ref);
    InlineWriteBarrier(dst, ref);
#else
    StoreObjectReference(dst, ref);
    InlineCheckedWriteBarrier(dst, ref);
#endif
}
FCIMPLEND

FCIMPL2(void, RhpAssignRefWithShadowStack, Object** dst, Object* ref)
{
    // This "overload" is only used by the class library.
    ASSERT(dst != nullptr);
    return RhpAssignRef(dst, ref);
}
FCIMPLEND
