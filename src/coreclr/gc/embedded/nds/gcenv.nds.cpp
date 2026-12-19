// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Both DS models execute managed code on the ARM9. Calico runs the ARM7.
#include <calico/system/thread.h>
#include <stdlib.h>
#include <malloc.h>
#include <stdio.h>
#include "embeddedplatform.h"

bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    size_t bytes = EmbeddedGetFlatWindowSize(NAOT_EMBEDDED_GC_WINDOW_SIZE_KB * 1024);
    if (!bytes || bytes >= 4 * 1024 * 1024)
        return false;
    *base = (uintptr_t)memalign(4096, bytes);
    *pageCount = bytes / 4096;
    return *base != 0;
}

bool EmbeddedPlatformMapPages(uintptr_t, size_t, bool)
{
    return true; // Flat backing already acquired at startup.
}

void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used)
{
    EmbeddedGetWindowCommitValues(limit, used);
}

void EmbeddedPlatformSleep(uint32_t milliseconds)
{
    while (milliseconds > 1000)
    {
        threadSleep(1000000);
        milliseconds -= 1000;
    }
    if (milliseconds)
        threadSleep(milliseconds * 1000);
    else
        threadYield();
}

// TODO-LLVM: Sleep on each yield so lower-priority threads run. Remove once YieldThread
// honours the switch count and escalates after repeated yields. See issue #434.
void EmbeddedPlatformYield() { threadSleep(1000); }
uint32_t EmbeddedPlatformProcessorCount() { return 1; }
uint32_t EmbeddedPlatformCurrentProcessor() { return 0; }
uint32_t EmbeddedPlatformProcessId() { return 1; }
void EmbeddedPlatformDebugBreak() { abort(); }
void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
    fwrite(message, 1, length, stderr);
}

size_t EmbeddedPlatformCacheSize() { return 4 * 1024; }
