// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "ShadowStack.inl"

static void EnumLlvmShadowStack(PTR_OBJECTREF bottom, PTR_OBJECTREF top, ScanFunc* callback, ScanContext* context)
{
    if (!context->promotion || bottom == top)
        return;

    LlvmShadowStackWalker stack(bottom, top);
    size_t slots;
    const uint8_t* gcMap;
    uintptr_t method;
    while (stack.Next(slots, gcMap, method))
    {
        top = (PTR_OBJECTREF)stack.Top();
        if (gcMap == nullptr)
            continue;

        // LSSA spills live roots at safepoints but LLVM may keep a second copy
        // in a register or on the machine stack. Pin the mapped shadow slots
        // (including interior pointers) so those copies stay valid.
        //
        // A mapped slot can still hold a stale value that points into an object the GC has freed. That is safe
        // even though the runtime's gcConservative setting is off on native targets: the setting only selects how
        // the runtime walks managed frames, while the GC always runs its conservative root checks in NativeAOT
        // (GCToEEInterface::GetBooleanConfigValue answers gcConservative=true to it). With them, a root that
        // points into free space or into a free object is ignored instead of pinned.
        for (size_t i = 0; i < slots; ++i)
        {
            if ((gcMap[i / 8] & (1u << (i % 8))) != 0)
                EnumGcRefsInRegionConservatively(top + i, top + i + 1, callback, context);
        }
    }

    EnumGcRefsInRegionConservatively(bottom, (PTR_OBJECTREF)stack.Top(), callback, context);
}
