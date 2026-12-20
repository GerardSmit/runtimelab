// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The process-wide memory barrier of the PS Vita, which can neither interrupt the threads of a process nor change
// the protection of its memory. Instead, a thread on each user core waits for a request at the highest user
// priority, so that it preempts any thread of a lower priority on its core. The context switch orders the accesses
// of the preempted thread, as the interrupt of a process-wide barrier does on other systems. A thread at the same
// priority or a higher one is not preempted, so threads that run managed code must have a lower priority (a higher
// number), which PalEmbeddedAttachThread checks.

#include <pthread.h>
#include <psp2/kernel/cpu.h>
#include <psp2/kernel/threadmgr.h>

#include "../minipalembedded.h"
#include "vitabarrier.h"

static SceUID s_barrierRequests[MINIPAL_VITA_USER_CORE_COUNT];
static SceUID s_barrierDone;
static pthread_mutex_t s_barrierLock = PTHREAD_MUTEX_INITIALIZER;

static int BarrierThread(SceSize argumentSize, void* argument)
{
    (void)argumentSize;
    SceUID request = *(SceUID*)argument;
    for (;;)
    {
        sceKernelWaitSema(request, 1, NULL);
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        sceKernelSignalSema(s_barrierDone, 1);
    }
    return 0;
}

bool minipal_embedded_initialize_memory_barrier(void)
{
    s_barrierDone = sceKernelCreateSema("ProcessWideBarrierDone", 0, 0, MINIPAL_VITA_USER_CORE_COUNT, NULL);
    if (s_barrierDone < 0)
    {
        return false;
    }

    for (int core = 0; core < MINIPAL_VITA_USER_CORE_COUNT; core++)
    {
        s_barrierRequests[core] = sceKernelCreateSema("ProcessWideBarrierRequest", 0, 0, 1, NULL);
        SceUID thread = sceKernelCreateThread("ProcessWideBarrier", BarrierThread, MINIPAL_VITA_BARRIER_PRIORITY, 0x4000, 0,
            SCE_KERNEL_CPU_MASK_USER_0 << core, NULL);
        if (s_barrierRequests[core] < 0 || thread < 0 ||
            sceKernelStartThread(thread, sizeof(SceUID), &s_barrierRequests[core]) < 0)
        {
            return false;
        }
    }

    return true;
}

void minipal_embedded_memory_barrier(void)
{
    pthread_mutex_lock(&s_barrierLock);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    for (int core = 0; core < MINIPAL_VITA_USER_CORE_COUNT; core++)
    {
        sceKernelSignalSema(s_barrierRequests[core], 1);
    }
    sceKernelWaitSema(s_barrierDone, MINIPAL_VITA_USER_CORE_COUNT, NULL);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    pthread_mutex_unlock(&s_barrierLock);
}
