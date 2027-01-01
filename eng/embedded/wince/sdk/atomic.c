// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The atomic library functions. ARMv4T and ARMv5TE have no exclusive loads and stores, so the compiler calls
// __atomic_* and __sync_* functions. All of them take one lock, for which Windows CE wakes the owner if a thread of a
// higher priority waits. The collector stops threads at safe points only, never inside these functions.

#include "wince.h"

static ce_lock lock;
static volatile int32_t lockState;

static inline unsigned irq_atomic_lock(void)
{
    while (__builtin_expect(lockState != 2, 0))
    {
        if (ce_InterlockedCompareExchange(&lockState, 1, 0) == 0)
        {
            ce_InitializeCriticalSection(&lock);
            ce_InterlockedCompareExchange(&lockState, 2, 1);
        }
        else if (lockState != 2)
            ce_Sleep(1);
    }
    ce_EnterCriticalSection(&lock);
    return 0;
}

static inline void irq_atomic_unlock(unsigned state)
{
    (void)state;
    ce_LeaveCriticalSection(&lock);
}

#define IRQ_ATOMIC_CUSTOM_LOCK
#define IRQ_ATOMIC_ALL_SIZES 1
#define IRQ_ATOMIC_HAS_SYNC_BARRIER
#include "../../../../src/native/minipal/embedded/irqatomic.h"

// These devices have one processor, which sees its own writes in order.
void wince_sync_synchronize(void) __asm__("__sync_synchronize");
void wince_sync_synchronize(void) { __asm__ volatile("" ::: "memory"); }
