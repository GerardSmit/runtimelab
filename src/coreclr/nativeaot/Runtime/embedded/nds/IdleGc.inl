// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "../../../../gc/embedded/nds/idlecollection.h"

// Optional poll by the ARM9 application thread, once per frame outside
// managed code. A host that cannot spare an uninterrupted young collection
// still reports a busy frame so we notice collections triggered by demand.
EXTERN_C void RhNdsIdleGc(uint32_t idle)
{
    Thread* thread = ThreadStore::GetCurrentThreadIfAvailable();
    if (thread == nullptr || thread->GetCurrentTransitionFrame_Llvm() != TOP_OF_STACK_MARKER)
        return;

    static NdsIdleCollection state;
    IGCHeap* heap = GCHeapUtilities::GetGCHeap();
    // Match get_gen0_min_size for a sub-2 MiB fixed segment.
    const uint32_t nursery = NAOT_EMBEDDED_GC_SOH_SIZE_KB * 1024u / 8;
    uint64_t allocated = heap->GetTotalAllocatedBytes();
    if (!state.Due(allocated, heap->CollectionCount(0, false), nursery, idle != 0))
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
