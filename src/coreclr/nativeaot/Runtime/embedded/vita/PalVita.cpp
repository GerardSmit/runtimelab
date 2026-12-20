// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The PAL of the PS Vita, see PalEmbedded.h.
//

#include <sal.h>
#include <stddef.h>
#include <stdint.h>
#include <psp2/kernel/clib.h>
#include <psp2/kernel/cpu.h>
#include <psp2/kernel/threadmgr.h>
#include <minipal/embedded/vita/vitabarrier.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include "PalEmbedded.h"

void PalEmbeddedAttachThread()
{
    // The process-wide memory barrier only preempts the threads of the user cores.
    if (sceKernelGetCpuId() >= MINIPAL_VITA_USER_CORE_COUNT)
    {
        PalPrintFatalError("Managed code can only run on threads of the user cores.\n");
        RhFailFast();
    }

    // The barrier only preempts a thread with a priority number above its own (a lower priority). A thread at
    // the barrier's priority or above would not be ordered, so its stores could stay invisible to the GC.
    if (sceKernelGetThreadCurrentPriority() <= MINIPAL_VITA_BARRIER_PRIORITY)
    {
        PalPrintFatalError("Managed code can only run on threads with a lower priority than the memory barrier threads: use a priority number above 64.\n");
        RhFailFast();
    }
}

bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh)
{
    SceKernelThreadInfo info;
    info.size = sizeof(info);
    if (sceKernelGetThreadInfo(0, &info) < 0)
    {
        return false;
    }
    *stackLow = info.stack;
    *stackHigh = (uint8_t*)info.stack + info.stackSize;
    return true;
}
