// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// RhEmbeddedIdleGc lets an embedded host offer idle frame time for a young collection
// (FEATURE_EMBEDDED_IDLE_GC, set by NAOT_EMBEDDED_GC_IDLE_COLLECTION in the console's toolchain file).

#if defined(FEATURE_EMBEDDED_IDLE_GC) && !defined(SERVER_GC)

#include "common.h"
#include "gcenv.h"
#include "gcenv.ee.h"
#include "gcheaputilities.h"
#include "forward_declarations.h"
#include "PalLimitedContext.h"
#include "slist.h"
#include "regdisplay.h"
#include "StackFrameIterator.h"
#include "thread.h"
#include "threadstore.h"
#include "threadstore.inl"
#include "thread.inl"
#include "idlecollection.h"

void FinalizeFinalizableObjects();

// Optional poll by the application thread, once per frame outside managed code.
// A host that cannot spare an uninterrupted young collection still reports a busy
// frame (idle == 0) so that collections triggered by demand are noticed.
EXTERN_C void RhEmbeddedIdleGc(uint32_t idle)
{
    Thread* thread = ThreadStore::GetCurrentThreadIfAvailable();
    if (thread == nullptr || thread->GetCurrentTransitionFrame_Llvm() != TOP_OF_STACK_MARKER)
        return;

    static EmbeddedIdleCollection state;
    IGCHeap* heap = GCHeapUtilities::GetGCHeap();
    // Match get_gen0_min_size for a fixed segment below 2 MiB, which the
    // toolchain settings require for this feature.
    const uint32_t nursery = NAOT_EMBEDDED_GC_SOH_SIZE_KB * 1024u / 8;
    uint64_t allocated = heap->GetTotalAllocatedBytes();
    if (!state.Due(allocated, heap->CollectionCount(0, false), nursery, NAOT_EMBEDDED_GC_IDLE_PERCENT, idle != 0))
        return;

    const int noGcRegion = 4; // GCLatencyMode.NoGCRegion
    if (thread->IsDoNotTriggerGcSet() || heap->GetGcLatencyMode() == noGcRegion ||
        heap->IsGCInProgressHelper(true))
        return;

    thread->SetDeferredTransitionFrameForNativeHelperThread();
    thread->DisablePreemptiveMode();
    heap->GarbageCollect(0, false, collection_blocking | collection_compacting);
    thread->EnablePreemptiveMode();
    state.Collected(allocated, heap->CollectionCount(0, false));
#if !defined(FEATURE_LLVM_MANAGED_THREADS)
    FinalizeFinalizableObjects();
#endif
}

#endif // FEATURE_EMBEDDED_IDLE_GC
