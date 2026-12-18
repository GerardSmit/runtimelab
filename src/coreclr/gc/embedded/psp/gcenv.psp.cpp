// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The embedded platform platform layer of the PSP, see embeddedplatform.h.
//
// The PSP has no MMU. The window is one block of the user partition that the runtime allocates at startup (a flat
// window, see embeddedwindow.cpp), so committing only marks and zeroes pages, and decommitting only unmarks them:
// the system cannot take them back, and a decommitted page stays accessible.

#include <stdint.h>
#include <stdio.h>

#include <pspiofilemgr.h>
#include <pspstdio.h>
#include <pspsysmem.h>
#include <pspthreadman.h>

#include "embeddedplatform.h"

static const size_t PageSize = 0x1000;

// The largest window that the host can ask for through _nativeaot_memory_size. The PSP has 52 MB of user memory at
// most, so this is a guess that only has to be larger than that.
static const size_t MaxWindowSize = 64 * 1024 * 1024;

// The id of the user partition of the kernel.
static const int UserPartition = 2;

bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    size_t size = EmbeddedGetFlatWindowSize((size_t)NAOT_EMBEDDED_GC_WINDOW_SIZE_KB * 1024);
    if (size > MaxWindowSize)
    {
        return false;
    }

    // The blocks of the partition are aligned to 256 bytes, so take a page more to align the window.
    SceUID block = sceKernelAllocPartitionMemory(UserPartition, "NativeAOT", PSP_SMEM_Low, (SceSize)(size + PageSize), NULL);
    if (block < 0)
    {
        return false;
    }

    *base = ((uintptr_t)sceKernelGetBlockHeadAddr(block) + PageSize - 1) & ~(uintptr_t)(PageSize - 1);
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
    sceKernelDelayThread((SceUInt)milliseconds * 1000);
}

// The scheduler runs strictly by priority, and sched_yield only lets threads of the same priority run, so sleep.
void EmbeddedPlatformYield(void)
{
    sceKernelDelayThread(1000);
}

// The PSP has one core.
uint32_t EmbeddedPlatformProcessorCount(void)
{
    return 1;
}

uint32_t EmbeddedPlatformCurrentProcessor(void)
{
    return 0;
}

// The PSP has one process and no id for it: newlib's getpid returns the id of the current thread.
uint32_t EmbeddedPlatformProcessId(void)
{
    return 1;
}

void EmbeddedPlatformDebugBreak(void)
{
    __builtin_trap();
}

// PPSSPP logs what is written to the standard streams, and so does PSPLink.
void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
    sceIoWrite(sceKernelStderr(), message, (SceSize)length);
}

// The Allegrex has no L2 cache, only 16 KB of data cache, so the size of the largest cache would give a tiny first
// generation. This is a guess, the value of the other embedded platforms, that has not been tuned on a PSP.
size_t EmbeddedPlatformCacheSize(void)
{
    return 256 * 1024;
}
