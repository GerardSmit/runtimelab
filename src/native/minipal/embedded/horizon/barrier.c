// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef NAOT_EMBEDDED_MULTICORE
#include "../barrier.c"
#else
#include <3ds.h>
#include <stdlib.h>
#include "../minipalembedded.h"
#include "horizonbarrier.h"

// Core 1 permits only a single system-core thread. It cannot accommodate
// both a barrier worker and arbitrary managed threads. Probe the additional
// application core (2) and fall back to core 0 on Old 3DS or restricted titles.
static LightLock lock;
static LightEvent request[2], done[2];
static bool available[2];

static void BarrierWorker(void* arg)
{
    unsigned index = (unsigned)(uintptr_t)arg;
    available[index] = minipal_horizon_cpu() == 2 * index;
    LightEvent_Signal(&done[index]);
    if (!available[index])
        return;
    for (;;)
    {
        LightEvent_Wait(&request[index]);
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        LightEvent_Signal(&done[index]);
    }
}

bool minipal_embedded_initialize_memory_barrier(void)
{
    bool isNew = false;
    if (R_FAILED(APT_CheckNew3DS(&isNew)) || !isNew)
        return true;
    LightLock_Init(&lock);
    for (int i = 1; i >= 0; i--)
    {
        LightEvent_Init(&request[i], RESET_ONESHOT);
        LightEvent_Init(&done[i], RESET_ONESHOT);
        if (!threadCreate(BarrierWorker, (void*)(uintptr_t)i, 8192, HORIZON_BARRIER_PRIORITY, i * 2, true))
            return i == 1;
        LightEvent_Wait(&done[i]);
        if (!available[i])
            return i == 1;
    }
    return true;
}

bool minipal_horizon_multicore(void)
{
    return available[0] && available[1];
}

bool minipal_horizon_can_attach(void)
{
    s32 priority;
    int cpu = minipal_horizon_cpu();
    if (!minipal_horizon_multicore())
        return cpu == 0;
    return (cpu == 0 || cpu == 2) && R_SUCCEEDED(svcGetThreadPriority(&priority, CUR_THREAD_HANDLE))
        && priority > HORIZON_BARRIER_PRIORITY;
}

void minipal_embedded_memory_barrier(void)
{
    if (!minipal_horizon_multicore())
    {
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        return;
    }
    LightLock_Lock(&lock);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    for (int i = 0; i < 2; i++)
        LightEvent_Signal(&request[i]);
    for (int i = 0; i < 2; i++)
        LightEvent_Wait(&done[i]);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    LightLock_Unlock(&lock);
}
#endif
