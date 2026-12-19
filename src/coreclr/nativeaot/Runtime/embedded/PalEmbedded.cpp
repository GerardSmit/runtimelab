// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The part of the PAL that all embedded platforms share, in place of the mmap-based parts of PalUnix.cpp.
//

#include <sal.h>
#include <string.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include "PalEmbedded.h"

// TODO-LLVM: serves the GC, PAL and System.Native from a fixed memory window instead of reserved virtual memory; remove
//   once the GC OS interface supports platforms without virtual memory. See issue #430.
// The embedded platforms cannot change the protection of heap pages: an inaccessible page is a page that is not
// committed. On embedded platforms with a flat window (see embeddedwindow.cpp), such a page stays accessible.
_Ret_maybenull_ _Post_writable_byte_size_(size) void* PalVirtualAlloc(uintptr_t size, uint32_t protect)
{
    if (protect != PAGE_READWRITE)
    {
        return NULL;
    }

    void* pMemory = EmbeddedReserveMemory(size, 0);
    if (pMemory != NULL && !EmbeddedCommitMemory(pMemory, size))
    {
        EmbeddedReleaseMemory(pMemory, size);
        return NULL;
    }
    return pMemory;
}

void PalVirtualFree(_In_ void* pAddress, uintptr_t size)
{
    EmbeddedReleaseMemory(pAddress, size);
}

UInt32_BOOL PalVirtualProtect(_In_ void* pAddress, uintptr_t size, uint32_t protect)
{
    uint8_t* pPageStart = ALIGN_DOWN((uint8_t*)pAddress, OS_PAGE_SIZE);
    size_t memSize = ALIGN_UP((uint8_t*)pAddress + size, OS_PAGE_SIZE) - pPageStart;

    switch (protect)
    {
    case PAGE_NOACCESS:
        return EmbeddedDecommitMemory(pPageStart, memSize);
    case PAGE_READWRITE:
        return EmbeddedCommitMemory(pPageStart, memSize);
    default:
        return UInt32_FALSE;
    }
}

int32_t PalEmbeddedGetModuleFileName(const char** moduleName)
{
    static const char embeddedModuleName[] = "EmbeddedModule";
    *moduleName = embeddedModuleName;
    return (int32_t)strlen(embeddedModuleName);
}

// The defaults of the optional per-embedded platform hooks, for the embedded platforms whose system knows the stacks of
// its threads, honors their detach state and frees their thread-locals. An embedded platform that needs them defines
// them in embedded/<os>.
__attribute__((weak)) void PalEmbeddedThreadStarted(size_t stackSize)
{
    (void)stackSize;
}

__attribute__((weak)) void PalEmbeddedThreadCreated(pthread_t thread)
{
    (void)thread;
}

__attribute__((weak)) void PalEmbeddedThreadExit()
{
}
