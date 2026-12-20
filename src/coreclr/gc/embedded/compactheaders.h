// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

// Keep the logical EEType base size and GC series unchanged. The static frozen
// image still includes preheaders. Finalizable instances use the otherwise
// omitted word at the end of the allocation for the finalizer-run flag.

// Initialized once, before the first managed allocation. Keep the range check
// inline for scans which may encounter objects from frozen segments.
extern "C"
{
    extern uintptr_t g_embeddedHeapStart;
    extern size_t g_embeddedHeapBytes;
}

inline bool EmbeddedInHeapWindow(const void* object)
{
    return (uintptr_t)object - g_embeddedHeapStart < g_embeddedHeapBytes;
}

template <typename MT>
inline size_t CompactHeaderSaving(MT* mt)
{
    // The GC's synthetic free-array type already uses the physical base size.
    return mt->GetBaseSize() > 2 * sizeof(void*) && !mt->HasFinalizer() ? sizeof(void*) : 0;
}

template <typename MT>
inline size_t CompactHeaderSaving(MT* mt, const void* object)
{
    return EmbeddedInHeapWindow(object) ? CompactHeaderSaving(mt) : 0;
}
