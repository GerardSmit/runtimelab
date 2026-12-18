// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The embedded platform platform layer of Horizon (Nintendo 3DS), see embeddedplatform.h.

#include <stdint.h>
#include <stdio.h>
#include <string.h>

extern "C"
{
#include <3ds/result.h>
#include <3ds/svc.h>
#include <3ds/os.h>
}

#include "embeddedplatform.h"
#ifdef NAOT_EMBEDDED_MULTICORE
#include <minipal/embedded/horizon/horizonbarrier.h>
#endif

static const size_t PageSize = 0x1000;

// libctru allocates its heap at the start of the heap area and sizes it at startup.
extern "C" uint32_t __ctru_heap;
extern "C" uint32_t __ctru_heap_size;

// The window is the part of the heap area above libctru's heap. Committing maps pages there and decommitting
// gives them back to the system.
bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    uintptr_t windowBase = (__ctru_heap + __ctru_heap_size + PageSize - 1) & ~(uintptr_t)(PageSize - 1);
    if (windowBase >= OS_HEAP_AREA_END)
    {
        static const char message[] =
            "The NativeAOT runtime has no memory for its heap: set __ctru_heap_size to leave room in the heap area.\n";
        EmbeddedPlatformDebugOutput(message, sizeof(message) - 1);
        return false;
    }

    *base = windowBase;
    *pageCount = (OS_HEAP_AREA_END - windowBase) / PageSize;
    return true;
}

bool EmbeddedPlatformMapPages(uintptr_t address, size_t size, bool map)
{
    u32 mappedAddress;
    // Like libctru, free with no permissions: Azahar rejects MEMPERM_DONTCARE.
    Result result = map
        ? svcControlMemory(&mappedAddress, address, 0, (u32)size, MEMOP_ALLOC, MEMPERM_READWRITE)
        : svcControlMemory(&mappedAddress, address, 0, (u32)size, MEMOP_FREE, (MemPerm)0);
    return R_SUCCEEDED(result);
}

// The process's commit limit and use, which include the image and libctru's heaps.
void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used)
{
    *limit = 0;
    *used = 0;

    Handle resourceLimit;
    if (R_FAILED(svcGetResourceLimit(&resourceLimit, CUR_PROCESS_HANDLE)))
    {
        return;
    }

    ResourceLimitType type = RESLIMIT_COMMIT;
    s64 value;
    if (R_SUCCEEDED(svcGetResourceLimitLimitValues(&value, resourceLimit, &type, 1)))
    {
        *limit = (uint64_t)value;
    }
    if (R_SUCCEEDED(svcGetResourceLimitCurrentValues(&value, resourceLimit, &type, 1)))
    {
        *used = (uint64_t)value;
    }
    svcCloseHandle(resourceLimit);
}

void EmbeddedPlatformSleep(uint32_t milliseconds)
{
    svcSleepThread((s64)milliseconds * 1000000);
}

// Horizon does not time-slice, and a zero sleep only yields to threads of the same priority.
void EmbeddedPlatformYield(void)
{
    svcSleepThread(1000000);
}

uint32_t EmbeddedPlatformProcessorCount(void)
{
#ifdef NAOT_EMBEDDED_MULTICORE
    if (minipal_horizon_multicore())
        return 2;
#endif
    return 1;
}

uint32_t EmbeddedPlatformCurrentProcessor(void)
{
#ifdef NAOT_EMBEDDED_MULTICORE
    // Expose contiguous logical indices for the two application cores.
    return minipal_horizon_multicore() && minipal_horizon_cpu() == 2 ? 1 : 0;
#else
    return 0;
#endif
}

// newlib's getpid is a stub that fails.
uint32_t EmbeddedPlatformProcessId(void)
{
    u32 processId;
    if (R_FAILED(svcGetProcessId(&processId, CUR_PROCESS_HANDLE)))
    {
        return 0;
    }
    return processId;
}

void EmbeddedPlatformDebugBreak(void)
{
    svcBreak(USERBREAK_ASSERT);
}

// The standard streams go nowhere unless the host opened a console or a debugger is attached.
void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
    svcOutputDebugString(message, (s32)length);
}

// The ARM11 MPCore of the original 3DS has no L2 cache; this sizes the first generation budget.
size_t EmbeddedPlatformCacheSize(void)
{
    return 256 * 1024;
}
