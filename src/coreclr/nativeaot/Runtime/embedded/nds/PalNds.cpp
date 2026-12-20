// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <calico/system/thread.h>
#include <errno.h>
#include <sys/time.h>
#include <time.h>
#include "PalEmbedded.h"

// devkitARM's newlib routes clock_gettime through this weak hook, and Calico
// only supplies gettimeofday. Answer CLOCK_REALTIME from the same real-time
// clock so minipal_get_system_time and DateTime.UtcNow see a valid time.
extern "C" int __syscall_clock_gettime(clockid_t clock, struct timespec* tp)
{
    struct timeval tv;
    if (clock != CLOCK_REALTIME)
    {
        errno = ENOSYS;
        return -1;
    }
    if (gettimeofday(&tv, nullptr) != 0)
        return -1;
    tp->tv_sec = tv.tv_sec;
    tp->tv_nsec = tv.tv_usec * 1000;
    return 0;
}

extern "C" uint32_t __stacksize__;
extern "C" char __sp_usr, __dtcm_bss_end;
extern "C" void* fake_heap_start;

static thread_local size_t s_stackSize;

void PalEmbeddedAttachThread() {}

extern "C" void PalEmbeddedThreadStarted(size_t stackSize)
{
    s_stackSize = stackSize;
}

bool PalEmbeddedGetStackBounds(void** low, void** high)
{
    uintptr_t bottom;
    uintptr_t top;
    if (s_stackSize)
    {
        // Calico newlib allocates the thread, its TLS and the requested stack
        // in that order when the caller provides no explicit stack address.
        bottom = (uintptr_t)threadGetSelf() + sizeof(Thread) + threadGetLocalStorageSize();
        top = bottom + s_stackSize;
    }
    else
    {
        // Calico's ARM9 startup moves large main stacks out of DTCM and
        // advances fake_heap_start to the top of the new main stack.
        top = (uintptr_t)&__sp_usr;
        bottom = (uintptr_t)&__dtcm_bss_end;
        if (__stacksize__ > top - bottom)
        {
            top = (uintptr_t)fake_heap_start;
            bottom = top - __stacksize__;
        }
    }

    uintptr_t sp = (uintptr_t)__builtin_frame_address(0);
    if (sp < bottom || sp >= top)
        return false; // Reject unregistered host stacks.
    *low = (void*)bottom;
    *high = (void*)top;
    return true;
}
