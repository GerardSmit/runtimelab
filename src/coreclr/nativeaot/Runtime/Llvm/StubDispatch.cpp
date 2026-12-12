// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "CommonTypes.h"
#include "CommonMacros.h"
#include "daccess.h"
#include "rhbinder.h"
#include "MethodTable.h"
#include "ObjectLayout.h"
#include "volatile.h"

//
// WASM uses a modified version of the regular dispatch cell mechanism. While ordinarily the dispatch stub would
// directly call the target when it has been found (in the cell, the cache or otherwise), for WASM we cannot do
// this because there is no signature-agnostic way to transfer control. Stated otherwise, the stubs would need to
// be specialized on a per-signature basis, resulting in significant code size overhead with intrusive changes to
// the rest of dispatch code, which expects globally unique stubs. Thus we leave calling the target to codegen and
// here only resolve it. This makes interface dispatch and the "resolve" flavor of the helper used for generic
// virtual methods one and the same.
//

// Keep in sync with the managed "System.Runtime.DispatchCell".
struct DispatchCell
{
    MethodTable* m_pMethodTable; // The type of the object that "m_pCode" was resolved for (the monomorphic case).
    PCODE m_pCode;
};

// Looks up the dispatch cache and, on a miss, resolves the target and updates the cell / cache.
extern "C" PCODE RhpResolveInterfaceMethod(void* pShadowStack, Object* pObject, DispatchCell* pCell);

FCIMPL2(PCODE, RhpResolveInterfaceDispatch, Object* pObject, DispatchCell* pCell)
{
    ASSERT(pObject != nullptr);

    // The managed side publishes the code before the type; reading the type first thus guarantees that the
    // code observed after a successful comparison is the one that belongs to it.
    MethodTable* pCachedType = VolatileLoad(&pCell->m_pMethodTable);
    if (pCachedType == pObject->GetMethodTable())
    {
        return pCell->m_pCode;
    }

    return RhpResolveInterfaceMethod(pShadowStack, pObject, pCell);
}
FCIMPLEND

// The helper used for resolving the targets of generic virtual methods (CORINFO_HELP_GVMLOOKUP_FOR_SLOT).
#ifdef _MSC_VER
// NAOT-LLVM: MSVC does not support symbol aliases; let the linker substitute the resolver instead.
#pragma comment(linker, "/alternatename:RhpDispatchResolve=RhpResolveInterfaceDispatch")
#else
extern "C" PCODE RhpDispatchResolve(void*, Object*, DispatchCell*) __attribute__((alias ("RhpResolveInterfaceDispatch")));
#endif
