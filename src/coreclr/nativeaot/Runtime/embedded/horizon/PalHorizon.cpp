// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The PAL of Horizon (Nintendo 3DS), see PalEmbedded.h.
//

#include <sal.h>
#include <stddef.h>
#include <stdint.h>
#include <sys/reent.h>
#include "config.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include "PalEmbedded.h"
#include <minipal/embedded/horizon/horizonbarrier.h>

// libctru's headers clash with the runtime's names (its "Thread" type), so declare what is used here.
// HorizonThread mirrors libctru's thread control block ("struct Thread_tag" in its internal.h), which
// holds the thread's stack.
struct HorizonThread
{
    uint32_t handle;
    void (*entrypoint)(void*);
    void* argument;
    int exitCode;
    bool detached;
    bool finished;
    struct _reent reent;
    void* stackTop;
};

extern "C" HorizonThread* threadGetCurrent();
extern "C" uint32_t __ctru_heap;
extern "C" uint32_t __stacksize__;
extern "C" const size_t __tdata_align;

void PalEmbeddedAttachThread()
{
#ifdef NAOT_EMBEDDED_MULTICORE
    if (!minipal_horizon_can_attach())
#else
    if (minipal_horizon_cpu() != 0)
#endif
    {
        PalPrintFatalError("Managed thread outside the 3DS barrier's CPU or priority range.\n");
        RhFailFast();
    }
}

// libctru moves the stack of the main thread to the start of its heap, and puts the stack of other threads
// after their control block (see threadCreate).
bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh)
{
    HorizonThread* thread = threadGetCurrent();
    if (thread == NULL)
    {
        *stackLow = (void*)(uintptr_t)__ctru_heap;
        *stackHigh = (void*)ALIGN_UP((uintptr_t)__ctru_heap + __stacksize__, 8);
    }
    else
    {
        size_t alignment = __tdata_align > 8 ? __tdata_align : 8;
        *stackLow = (uint8_t*)thread + ALIGN_UP(sizeof(HorizonThread), alignment);
        *stackHigh = thread->stackTop;
    }
    return true;
}
