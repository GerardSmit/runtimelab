// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <stdlib.h>

#include "CommonTypes.h"
#include "CommonMacros.h"

#include "../VirtualUnwind.h"

// This variable is defined here in native code because:
//  1) Unmanaged thread locals are currently much more efficient than managed ones.
//  2) Push/pop functions do not need the shadow stack argument.
//
PLATFORM_THREAD_LOCAL SparseVirtualUnwindFrame* t_pLastSparseVirtualUnwindFrame = nullptr;

FCIMPL_NO_SS(void, RhpPushSparseVirtualUnwindFrame, SparseVirtualUnwindFrame* pFrame, void* pUnwindTable, size_t unwindIndex)
{
    InlinePushSparseVirtualUnwindFrame(pFrame, pUnwindTable, unwindIndex);
}
FCIMPLEND

FCIMPL_NO_SS(void, RhpPopSparseVirtualUnwindFrame)
{
    InlinePopSparseVirtualUnwindFrame(t_pLastSparseVirtualUnwindFrame);
}
FCIMPLEND

FCIMPL0(SparseVirtualUnwindFrame**, RhpGetLastSparseVirtualUnwindFrameRef)
{
    return &t_pLastSparseVirtualUnwindFrame;
}
FCIMPLEND

FCIMPL0(void*, RhpGetLastPreciseVirtualUnwindFrame)
{
    return static_cast<uint8_t*>(pShadowStack) - sizeof(void*);
}
FCIMPLEND

// The managed exception handling for funclets calls these. Code compiled with LLVM has no funclets that the runtime
// calls, so nothing uses it, but an app can keep it for reflection.
FCIMPL4(void*, RhpCallCatchFunclet, void* pException, void* pHandlerIP, void* pRegDisplay, void* pExInfo)
{
    abort();
}
FCIMPLEND

FCIMPL2(void, RhpCallFinallyFunclet, void* pHandlerIP, void* pRegDisplay)
{
    abort();
}
FCIMPLEND

FCIMPL3(FC_BOOL_RET, RhpCallFilterFunclet, void* pException, void* pFilterIP, void* pRegDisplay)
{
    abort();
}
FCIMPLEND
