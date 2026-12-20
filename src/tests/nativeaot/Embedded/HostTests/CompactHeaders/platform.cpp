// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Single-threaded 32-bit test host. Use the embedded page allocator over a flat window.
#include "embedded/embeddedplatform.h"
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
bool EmbeddedPlatformInitializeWindow(uintptr_t *base, size_t *n)
{
#ifdef NAOT_EMBEDDED_GC_WINDOW_SIZE_KB
    *n = NAOT_EMBEDDED_GC_WINDOW_SIZE_KB / 4;
#else
    const char* mib = getenv("HEADER_WINDOW_MIB");
    *n = mib ? (size_t)atoi(mib) * 256 : 8192;
    if (*n < 512 || *n > 8192)
        return false;
#endif
    *base = (uintptr_t)aligned_alloc(65536, *n * 4096);
    return *base != 0;
}
static size_t committed;
size_t peakCommitted;

bool EmbeddedPlatformMapPages(uintptr_t, size_t bytes, bool map)
{
    committed = map ? committed + bytes : committed - bytes;
    if (committed > peakCommitted)
        peakCommitted = committed;
    return true;
}
void EmbeddedPlatformGetCommitValues(uint64_t *limit, uint64_t *used)
{
    EmbeddedGetWindowCommitValues(limit, used);
}
void EmbeddedPlatformSleep(uint32_t)
{
}
void EmbeddedPlatformYield()
{
}
uint32_t EmbeddedPlatformProcessorCount()
{
    return 1;
}
uint32_t EmbeddedPlatformCurrentProcessor()
{
    return 0;
}
uint32_t EmbeddedPlatformProcessId()
{
    return 1;
}
void EmbeddedPlatformDebugBreak()
{
    abort();
}
void EmbeddedPlatformDebugOutput(const char *msg, size_t len)
{
    fwrite(msg, 1, len, stderr);
}
size_t EmbeddedPlatformCacheSize()
{
    return 256 * 1024;
}
extern "C"
{
    thread_local size_t minipal_cached_thread_id = 1;
    size_t minipal_get_current_thread_id_no_cache()
    {
        return 1;
    }
    int64_t minipal_hires_ticks()
    {
        timespec ts;
        clock_gettime(CLOCK_MONOTONIC, &ts);
        return ts.tv_sec * 1000000000LL + ts.tv_nsec;
    }
    int64_t minipal_hires_tick_frequency()
    {
        return 1000000000;
    }
    int64_t minipal_lowres_ticks()
    {
        return minipal_hires_ticks() / 1000000;
    }
    bool minipal_initialize_memory_barrier_process_wide()
    {
        return true;
    }
    void minipal_memory_barrier_process_wide()
    {
    }
}
