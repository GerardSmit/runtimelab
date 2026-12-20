// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The PAL of the PSP, see PalEmbedded.h.
//

#include <sal.h>
#include <stddef.h>
#include <stdint.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include <pspthreadman.h>

#include "PalEmbedded.h"

// The PSP has one core, so every thread can run managed code.
void PalEmbeddedAttachThread()
{
    // The kernel must save this thread's VFPU registers on a context switch.
    if (sceKernelChangeCurrentThreadAttr(0, PSP_THREAD_ATTR_VFPU) < 0)
    {
        RhFailFast();
    }
}

bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh)
{
    SceKernelThreadInfo info;
    info.size = sizeof(info);
    if (sceKernelReferThreadStatus(sceKernelGetThreadId(), &info) < 0)
    {
        return false;
    }

    *stackLow = info.stack;
    *stackHigh = (uint8_t*)info.stack + info.stackSize;
    return true;
}
