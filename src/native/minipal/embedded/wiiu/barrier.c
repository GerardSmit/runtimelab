// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef NAOT_EMBEDDED_MULTICORE
#include "../barrier.c"
#else
#include <coreinit/core.h>
#include <coreinit/mutex.h>
#include <coreinit/semaphore.h>
#include <coreinit/thread.h>
#include "../minipalembedded.h"

// As on Vita, preempt managed code on every participating CPU. A local sync
// alone cannot order stores issued by another PowerPC core.
static OSThread workers[3];
static unsigned char stacks[3][16384] __attribute__((aligned(32)));
static OSSemaphore request[3], done;
static OSMutex lock;

static int BarrierWorker(int core, void* unused)
{
    (void)unused;
    for (;;)
    {
        OSWaitSemaphore(&request[core]);
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        OSSignalSemaphore(&done);
    }
}

bool minipal_embedded_initialize_memory_barrier(void)
{
    if (OSGetCoreCount() != 3)
        return false;
    OSInitMutex(&lock);
    OSInitSemaphore(&done, 0);
    for (int i = 0; i < 3; i++)
    {
        OSInitSemaphore(&request[i], 0);
        if (!OSCreateThread(&workers[i], BarrierWorker, i, NULL,
                stacks[i] + sizeof(stacks[i]), sizeof(stacks[i]), 0, 1 << i))
            return false;
        OSResumeThread(&workers[i]);
    }
    return true;
}

void minipal_embedded_memory_barrier(void)
{
    OSLockMutex(&lock);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    for (int i = 0; i < 3; i++)
        OSSignalSemaphore(&request[i]);
    for (int i = 0; i < 3; i++)
        OSWaitSemaphore(&done);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    OSUnlockMutex(&lock);
}
#endif
