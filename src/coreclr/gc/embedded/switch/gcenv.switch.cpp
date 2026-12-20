// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The embedded platform layer of the Nintendo Switch (Horizon OS with libnx), see embeddedplatform.h.
//
// The window is one block that the runtime allocates from newlib's heap at startup (a flat window, see
// embeddedwindow.cpp), so committing only marks and zeroes pages, and decommitting only unmarks them. libnx gives the
// process's free memory to newlib's heap when it starts, so the window cannot be mapped page by page outside of it.

#include <malloc.h>
#include <stdint.h>

extern "C"
{
#include <switch/types.h>
#include <switch/result.h>
#include <switch/kernel/svc.h>
}

#include "embeddedplatform.h"

static const size_t PageSize = 0x1000;

// The size of the window if the host does not set _nativeaot_memory_size. An application has a few GB and an applet a
// few hundred MB, and the GC uses half of the window for its regions.
static const size_t DefaultWindowSize = 128 * 1024 * 1024;

bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    size_t size = EmbeddedGetFlatWindowSize(DefaultWindowSize);
    void* window = memalign(PageSize, size);
    if (window == nullptr)
    {
        static const char message[] =
            "The NativeAOT runtime could not allocate its memory window: set _nativeaot_memory_size to a smaller size.\n";
        EmbeddedPlatformDebugOutput(message, sizeof(message) - 1);
        return false;
    }

    *base = (uintptr_t)window;
    *pageCount = size / PageSize;
    return true;
}

// The window is backed from the start.
bool EmbeddedPlatformMapPages(uintptr_t address, size_t size, bool map)
{
    (void)address;
    (void)size;
    (void)map;
    return true;
}

// The memory that the runtime can use is the window, whatever the rest of the system has free.
void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used)
{
    EmbeddedGetWindowCommitValues(limit, used);
}

void EmbeddedPlatformSleep(uint32_t milliseconds)
{
    svcSleepThread((s64)milliseconds * 1000000);
}

// Horizon only time-slices the threads of its lowest priorities, and a zero sleep only yields to threads of the same
// priority.
void EmbeddedPlatformYield(void)
{
    svcSleepThread(1000000);
}

// The runtime only runs managed code on one core (see PalEmbeddedAttachThread).
uint32_t EmbeddedPlatformProcessorCount(void)
{
    return 1;
}

uint32_t EmbeddedPlatformCurrentProcessor(void)
{
    return 0;
}

// newlib's getpid is a stub that fails.
uint32_t EmbeddedPlatformProcessId(void)
{
    u64 processId;
    if (R_FAILED(svcGetProcessId(&processId, CUR_PROCESS_HANDLE)))
    {
        return 0;
    }
    return (uint32_t)processId;
}

// Stops in an attached debugger, and ends the process otherwise.
void EmbeddedPlatformDebugBreak(void)
{
    svcBreak(BreakReason_Assert, 0, 0);
}

// The standard streams go nowhere unless the host redirects them, for example with consoleDebugInit.
void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
    svcOutputDebugString(message, length);
}

// The L2 cache that the four Cortex-A57 cores share. This sizes the first generation budget.
size_t EmbeddedPlatformCacheSize(void)
{
    return 2 * 1024 * 1024;
}
