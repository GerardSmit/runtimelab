// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Windows CE (Pocket PC and Windows Mobile).
#include <stdlib.h>
#include "../../../../../eng/embedded/wince/sdk/wince.h"
#include "embeddedplatform.h"

#define MEM_COMMIT 0x1000
#define MEM_RESERVE 0x2000
#define MEM_DECOMMIT 0x4000
#define PAGE_NOACCESS 1
#define PAGE_READWRITE 4

// Up to Windows CE 5 a process has 32 MB of addresses, for its program, libraries, heaps and stacks. The system puts a
// reservation of 2 MB or more that is not accessible outside of them, in an area that the processes share, and its
// pages take no memory until they are committed.
bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    size_t bytes = EmbeddedGetFlatWindowSize(NAOT_EMBEDDED_GC_WINDOW_SIZE_KB * 1024);
    // Another program can have taken most of the area.
    for (; bytes >= 4 * 1024 * 1024; bytes = (bytes / 2) & ~(size_t)0x1ffff)
    {
        void* window = ce_VirtualAlloc(nullptr, bytes, MEM_RESERVE, PAGE_NOACCESS);
        if (window != nullptr)
        {
            *base = (uintptr_t)window;
            *pageCount = bytes / 4096;
            return true;
        }
    }
    return false;
}

bool EmbeddedPlatformMapPages(uintptr_t address, size_t size, bool map)
{
    return map ? ce_VirtualAlloc((void*)address, size, MEM_COMMIT, PAGE_READWRITE) != nullptr
               : ce_VirtualFree((void*)address, size, MEM_DECOMMIT) != 0;
}

void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used)
{
    // The program memory of the device, which is less than the window on a device with 32 MB.
    EmbeddedGetWindowCommitValues(limit, used);
    ce_memorystatus status = {};
    status.length = sizeof(status);
    ce_GlobalMemoryStatus(&status);
    uint64_t possible = *used + status.availPhys;
    if (status.availPhys != 0 && possible < *limit)
        *limit = possible;
}

void EmbeddedPlatformSleep(uint32_t milliseconds) { ce_Sleep(milliseconds); }
void EmbeddedPlatformYield() { ce_Sleep(1); }
uint32_t EmbeddedPlatformProcessorCount() { return 1; }
uint32_t EmbeddedPlatformCurrentProcessor() { return 0; }
uint32_t EmbeddedPlatformProcessId() { return 1; }
void EmbeddedPlatformDebugBreak() { abort(); }
// The standard error of the C library goes to the debugger and the log file already.
void EmbeddedPlatformDebugOutput(const char*, size_t) { }
size_t EmbeddedPlatformCacheSize() { return 16 * 1024; }
