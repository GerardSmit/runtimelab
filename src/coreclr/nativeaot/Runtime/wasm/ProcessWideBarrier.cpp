// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// The process-wide memory barrier ("Interlocked.MemoryBarrierProcessWide") of threaded WebAssembly.
//
// Other platforms make every processor that runs a thread of the process execute a full fence (an
// inter-processor interrupt, "membarrier" or "FlushProcessWriteBuffers"). WebAssembly cannot interrupt other
// threads, so a barrier asks them to fence instead, the way GC suspension asks them to stop:
//
// - The caller publishes a new barrier number and sets "TrapThreadsFlags::ProcessWideBarrier", which makes
//   every GC poll of managed code call "RhpGcPoll".
// - A thread in cooperative mode fences in "RhpGcPoll" and records the barrier number it saw.
// - A thread in preemptive mode runs no managed code. It released its accesses with the switch to preemptive
//   mode. When it switches back, it stores its mode and then reads the trap flag, both sequentially consistent
//   (see "Thread::EnterCooperativeModeForTrapCheck"): either the caller sees the switch and waits for the thread,
//   or the thread sees the flag and with it what the caller wrote before. So it counts as having passed the barrier.
// - The caller waits until every other thread has passed the barrier.
//
// Each thread's accesses are thus split by a full fence at a point between the start and the end of the
// barrier, which is what the asymmetric synchronization built on the barrier relies on. The runtime's own
// barriers (GC suspension, the card table and write watch) keep using "minipal_memory_barrier_process_wide":
// they run while threads are being suspended, and the threads order their own transitions.
//

#ifdef FEATURE_WASM_MANAGED_THREADS

#include "common.h"
#include "gcenv.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include "daccess.h"
#include "PalLimitedContext.h"
#include "Pal.h"
#include "rhassert.h"
#include "slist.h"
#include "regdisplay.h"
#include "StackFrameIterator.h"
#include "thread.h"
#include "holder.h"
#include "rhbinder.h"
#include "threadstore.h"
#include "threadstore.inl"
#include "thread.inl"
#include <minipal/time.h>

// The number of the last barrier that was started. Barriers are serialized by the thread store lock.
static uint64_t s_processWideBarrier;

// Called from a GC poll while "TrapThreadsFlags::ProcessWideBarrier" is set.
void Thread::AcknowledgeProcessWideBarrier()
{
    ASSERT(ThreadStore::GetCurrentThread() == this);
    ASSERT(IsCurrentThreadInCooperativeMode());

    uint64_t barrier = __atomic_load_n(&s_processWideBarrier, __ATOMIC_SEQ_CST);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    __atomic_store_n(&m_processWideBarrierAck, barrier, __ATOMIC_SEQ_CST);
}

// Whether this thread has fenced since the given barrier started, or runs no managed code.
bool Thread::HasPassedProcessWideBarrier(uint64_t barrier)
{
    if (__atomic_load_n(&m_processWideBarrierAck, __ATOMIC_ACQUIRE) >= barrier)
    {
        return true;
    }

    // In preemptive mode, or not started yet (TOP_OF_STACK_MARKER).
    return __atomic_load_n(&m_pTransitionFrame, __ATOMIC_SEQ_CST) != NULL;
}

void MemoryBarrierProcessWideAtGcPolls()
{
    // Order the caller's accesses before the barrier.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);

    // Keeps threads from starting or exiting while they are checked, and serializes the barrier with GC
    // suspension, which also changes "RhpTrapThreads". Taking it switches to preemptive mode, so a
    // suspension that is waiting for this thread does not wait for the barrier.
    ThreadStore* pThreadStore = GetThreadStore();
    pThreadStore->LockThreadStore();

    uint64_t barrier = __atomic_add_fetch(&s_processWideBarrier, 1, __ATOMIC_SEQ_CST);
    __atomic_fetch_or(&RhpTrapThreads, (uint32_t)TrapThreadsFlags::ProcessWideBarrier, __ATOMIC_SEQ_CST);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);

    Thread* pThisThread = ThreadStore::GetCurrentThreadIfAvailable();
    uint32_t usecsSinceYield = 0;
    while (true)
    {
        bool passed = true;
        FOREACH_THREAD(pTargetThread)
        {
            if ((pTargetThread != pThisThread) && !pTargetThread->HasPassedProcessWideBarrier(barrier))
            {
                passed = false;
                break;
            }
        }
        END_FOREACH_THREAD

        if (passed)
            break;

        minipal_microdelay(5, &usecsSinceYield);
        if (usecsSinceYield > 1000)
        {
            PalSwitchToThread();
            usecsSinceYield = 0;
        }
    }

    __atomic_fetch_and(&RhpTrapThreads, ~(uint32_t)TrapThreadsFlags::ProcessWideBarrier, __ATOMIC_SEQ_CST);
    pThreadStore->UnlockThreadStore();

    // Order the caller's accesses after the barrier.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
}

#endif // FEATURE_WASM_MANAGED_THREADS
