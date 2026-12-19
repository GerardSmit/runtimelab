// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The embedded platform layer of the Wii, Wii U and GameCube, see embeddedplatform.h.
//
// The window is one block that the runtime allocates at startup (a flat window, see embeddedwindow.cpp), so
// committing only marks and zeroes pages, and decommitting only unmarks them: the system cannot take them back,
// and a decommitted page stays accessible. The block is one that the host places (_nativeaot_memory_reserve), or
// else one that newlib allocates from the application heap.

#include <malloc.h>
#include <stdint.h>
#include <time.h>

#ifdef TARGET_WIIU
#include <coreinit/core.h>
#include <coreinit/debug.h>
#include <coreinit/thread.h>
#include <coreinit/time.h>
#else
#include <ogc/system.h>
#endif

#include "embeddedplatform.h"

static const size_t PageSize = 0x1000;

#if defined(TARGET_WIIU)
// WUT allocates the window from the application heap.
static const size_t MaxWindowSize = 1024 * 1024 * 1024;
#elif defined(TARGET_GAMECUBE)
// There is no MEM2 on the GameCube.
static const size_t MaxWindowSize = 24 * 1024 * 1024;
#else
// The Wii has 24 MB of MEM1 and 64 MB of MEM2, shared with the code, the stacks and the libraries.

// The largest window that the host can ask for through _nativeaot_memory_size. This is a guess that only has to be
// larger than what the Wii has to give.
static const size_t MaxWindowSize = 64 * 1024 * 1024;
#endif

// The host can place the window itself, aligned to the alignment it is given. newlib's heap moves on to MEM2 for
// good once MEM1 cannot take a request, so a window from newlib would leave the rest of MEM1 unused; a host can
// take it off the top of an arena instead, where the heap does not reach.
extern "C" __attribute__((weak)) void* _nativeaot_memory_reserve(size_t size, size_t alignment);

bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    size_t size = EmbeddedGetFlatWindowSize((size_t)NAOT_EMBEDDED_GC_WINDOW_SIZE_KB * 1024);
    if (size > MaxWindowSize)
    {
        return false;
    }

    void* window = &_nativeaot_memory_reserve != nullptr ? _nativeaot_memory_reserve(size, PageSize) : memalign(PageSize, size);
    if (window == nullptr)
    {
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
#ifdef TARGET_WIIU
    // Use the scheduler directly, including when a managed thread yields.
    OSSleepTicks(OSMillisecondsToTicks((uint64_t)milliseconds));
#else
    timespec duration = { (time_t)(milliseconds / 1000), (long)(milliseconds % 1000) * 1000000 };
    nanosleep(&duration, nullptr);
#endif
}

// TODO-LLVM: Sleep on each yield so lower-priority threads run. Remove once YieldThread
// honours the switch count and escalates after repeated yields. See issue #434.
void EmbeddedPlatformYield(void)
{
    EmbeddedPlatformSleep(1);
}

// Wii and GameCube have one core. The default Wii U PAL pins managed threads to CPU 1.
uint32_t EmbeddedPlatformProcessorCount(void)
{
#ifdef NAOT_EMBEDDED_MULTICORE
    return OSGetCoreCount();
#else
    return 1;
#endif
}

uint32_t EmbeddedPlatformCurrentProcessor(void)
{
#ifdef NAOT_EMBEDDED_MULTICORE
    return OSGetCoreId();
#else
    return 0;
#endif
}

// Each port runs one application process.
uint32_t EmbeddedPlatformProcessId(void)
{
    return 1;
}

void EmbeddedPlatformDebugBreak(void)
{
    __builtin_trap();
}

// Dolphin shows what is written to its OSReport UART. SYS_Report writes nothing on a retail console.
void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
#ifdef TARGET_WIIU
    OSReport("%.*s", (int)length, message);
#else
    SYS_Report("%.*s", (int)length, message);
#endif
}

size_t EmbeddedPlatformCacheSize(void)
{
#ifdef TARGET_WIIU
    return 2 * 1024 * 1024; // CPU 1
#else
    return 256 * 1024;
#endif
}
