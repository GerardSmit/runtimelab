// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The PAL of the Nintendo Switch (Horizon OS with libnx), see PalEmbedded.h.
//

#include <sal.h>
#include <stddef.h>
#include <stdint.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include "PalEmbedded.h"

// libnx's headers clash with the runtime's names (its "Thread" type), so declare what is used here. SwitchThread mirrors
// libnx's Thread (switch/kernel/thread.h), which records the stack of every thread that libnx knows, the main thread
// included.
struct SwitchThread
{
    uint32_t handle;
    bool ownsStackMemory;
    void* stackMemory;
    void* stackMirror;
    size_t stackSize;
    void** tlsArray;
    SwitchThread* next;
    SwitchThread** previousNext;
};

extern "C" SwitchThread* threadGetSelf();
extern "C" uint32_t svcGetThreadCoreMask(int32_t* idealCore, uint64_t* affinityMask, uint32_t thread);
extern "C" uint32_t svcSetThreadCoreMask(uint32_t thread, int32_t idealCore, uint32_t affinityMask);
extern "C" uint32_t envGetMainThreadHandle();

static const uint32_t CurrentThreadHandle = 0xFFFF8000;

// The core that runs managed code: the ideal core of the main thread when the first thread attached.
static int32_t s_managedCore = -1;

void PalEmbeddedAttachThread()
{
    // The process-wide memory barrier only orders the accesses of the current core (see
    // minipal_memory_barrier_process_wide), so all managed code runs on one core: the ideal core of the main thread,
    // which is the process's default core. libnx's pthreads may run on any core of the process, so every thread that
    // attaches, the runtime's own included, is pinned to that core. A thread that is moved to another core leaves its
    // core before svcSetThreadCoreMask returns.
    int32_t core = __atomic_load_n(&s_managedCore, __ATOMIC_ACQUIRE);
    if (core < 0)
    {
        uint64_t affinityMask;
        int32_t unset = -1;
        if (svcGetThreadCoreMask(&core, &affinityMask, envGetMainThreadHandle()) != 0)
        {
            core = -1;
        }
        else if (!__atomic_compare_exchange_n(&s_managedCore, &unset, core, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        {
            core = unset;
        }
    }

    if (core < 0 || svcSetThreadCoreMask(CurrentThreadHandle, core, 1u << core) != 0)
    {
        PalPrintFatalError("The thread that runs managed code could not be pinned to the core of the main thread.\n");
        RhFailFast();
    }
}

// A thread runs on the mirror of its stack, which libnx maps when it creates the thread.
bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh)
{
    SwitchThread* thread = threadGetSelf();
    uint8_t* low = (uint8_t*)thread->stackMirror;
    uint8_t* high = low + thread->stackSize;
    uint8_t* frame = (uint8_t*)__builtin_frame_address(0);
    if (frame < low || frame >= high)
    {
        return false;
    }

    *stackLow = low;
    *stackHigh = high;
    return true;
}

// libsysbase's pthread_create passes libnx only the entry point and the stack, so the threads that the runtime and
// System.Native create with PTHREAD_CREATE_DETACHED stay joinable. pthread_detach calls the host's
// __syscall_thread_detach, which libnx does not define. Without it, a thread that ends keeps its stack and its handle.
void PalEmbeddedThreadCreated(pthread_t thread)
{
    pthread_detach(thread);
}
