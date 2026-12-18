// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <sal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <malloc.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include <coreinit/thread.h>
#include "PalEmbedded.h"

void PalEmbeddedAttachThread()
{
#ifdef NAOT_EMBEDDED_MULTICORE
    // Priority zero is reserved for the process-wide barrier.
    if (OSGetThreadPriority(OSGetCurrentThread()) <= 0 ||
        !OSSetThreadAffinity(OSGetCurrentThread(), OS_THREAD_ATTRIB_AFFINITY_ANY))
#else
    if (!OSSetThreadAffinity(OSGetCurrentThread(), OS_THREAD_ATTRIB_AFFINITY_CPU1))
#endif
    {
        RhFailFast();
    }
}

bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh)
{
    OSThread* thread = OSGetCurrentThread();
    *stackLow = thread->stackEnd;
    *stackHigh = thread->stackStart;
    return (uintptr_t)*stackLow < (uintptr_t)*stackHigh;
}

// Slots 14 and 15 belong to WUT. Reserve 12 and 13 for this runtime.
static void* GetThreadStorage() { return OSGetThreadSpecific(OS_THREAD_SPECIFIC_12); }
static void SetThreadStorage(void* value) { OSSetThreadSpecific(OS_THREAD_SPECIFIC_12, value); }

static void CleanupThread(OSThread* thread, void* stack)
{
    PalEmbeddedDetachCurrentThread();
    auto previous = (OSThreadCleanupCallbackFn)OSGetThreadSpecific(OS_THREAD_SPECIFIC_13);
    if (previous != nullptr)
    {
        previous(thread, stack);
    }
}

// TODO-LLVM: detaches threads through a WUT cleanup callback because the C library never runs thread-local
//   destructors; remove once the PAL has a thread-exit notification that does not need them. See issue #429.
static void HookThreadExit()
{
    auto previous = OSSetThreadCleanupCallback(OSGetCurrentThread(), CleanupThread);
    OSSetThreadSpecific(OS_THREAD_SPECIFIC_13, (void*)previous);
}

#include "../EmuTls.h"

void PalEmbeddedThreadExit()
{
    FreeThreadStorage();
}
