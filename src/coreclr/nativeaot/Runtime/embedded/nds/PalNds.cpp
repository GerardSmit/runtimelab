// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <calico/system/thread.h>
#include "PalEmbedded.h"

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
