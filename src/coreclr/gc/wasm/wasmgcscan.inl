// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

void WasmGCHeap::Promote(Object** slot, ScanContext* sc, uint32_t flags)
{
    UNREFERENCED_PARAMETER(sc);
    auto* heap = static_cast<WasmGCHeap*>(g_theGCHeap);
    heap->Mark(*slot, flags);
}

void WasmGCHeap::Collect(gc_reason reason, unsigned generation)
{
    if (m_noGc)
        LeaveNoGCRegion(is_induced(reason) ? end_no_gc_induced : end_no_gc_alloc_exceeded);

    // NativeAOT publishes the transition frame while entering preemptive
    // mode. SuspendEE and RestartEE also set and clear the GC-in-progress flag.
    bool wasCooperative = GCToEEInterface::EnablePreemptiveGC();
    GCToEEInterface::SuspendEE(SUSPEND_FOR_GC);
    if (wasCooperative)
        GCToEEInterface::DisablePreemptiveGC();

    GCToEEInterface::GcEnumAllocContexts([](gc_alloc_context* context, void* arg)
    {
        static_cast<WasmGCHeap*>(arg)->FixAllocContext(context, arg, nullptr);
    }, this);

    int verify = GCConfig::GetHeapVerifyLevel();
    if ((verify & GCConfig::HEAPVERIFY_GC) && !(verify & GCConfig::HEAPVERIFY_POST_GC_ONLY))
        VerifyHeap(false);

    ++m_count;
    m_condemned = generation;
    // Give transient survivors another chance to die in the nursery.
    // Promote at least once every sixteen passes and on explicit requests.
    m_deferPromotion = generation == 0 && reason == reason_alloc_soh &&
                       m_trackWrites && m_deferred < 15 && m_genBytes[0] <= m_budget / 32;
    BeginCollection();
    GCToEEInterface::DiagGCStart(generation, is_induced(reason));
    GCToEEInterface::GcStartWork(generation, max_generation);

    ScanContext sc;
    sc.thread_number = 0;
    sc.thread_count = 1;
    sc.promotion = true;
    GCToEEInterface::BeforeGcScanRoots(generation, false, false);
    if (generation < max_generation)
        ScanOlderBlocks();

    // The handle tables and the finalization queue are aged like on the
    // workstation heap, so a nursery pass only scans entries that can
    // refer to the generations it collects. The heap also filters out
    // older targets itself.
#ifdef FEATURE_SIZED_REF_HANDLES
    if (GCToEEInterface::GetTotalNumSizedRefHandles() != 0)
        GCScan::GcScanSizedRefs(Promote, generation, max_generation, &sc);
#endif
    GCScan::GcScanRoots(Promote, generation, max_generation, &sc);
#ifdef FEATURE_PREMORTEM_FINALIZATION
    m_finalize.GcScanRoots(Promote, 0, &sc);
#endif
    GCScan::GcScanHandles(Promote, generation, max_generation, &sc);
    // Ref_ScanDependentHandlesForPromotion iterates to a fixed point because
    // our single marker traces the entire graph of each secondary synchronously.
    GCScan::GcDhInitialScan(Promote, generation, max_generation, &sc);
    GCToEEInterface::AfterGcScanRoots(generation, max_generation, &sc);

    // Short weak references die before finalization. Newly queued objects
    // can keep both dependent handle secondaries and long weak targets alive.
    GCScan::GcShortWeakPtrScan(generation, max_generation, &sc);
#ifdef FEATURE_PREMORTEM_FINALIZATION
    bool haveFinalizers = ScanForFinalization(generation);
    GCToEEInterface::DiagWalkFReachableObjects(this);
    if (haveFinalizers && GCScan::GcDhUnpromotedHandlesExist(&sc))
        GCScan::GcDhReScan(&sc);
#endif
    GCScan::GcWeakPtrScan(generation, max_generation, &sc);
    GCScan::GcWeakPtrScanBySingleThread(generation, max_generation, &sc);

    GCToEEInterface::DiagWalkSurvivors(this, false);
    GCScan::GcRuntimeStructuresValid(FALSE);
    Sweep(reason);
    // A deferring nursery pass keeps every survivor in Gen0. Otherwise all
    // survivors of the collected generations are one generation older.
    if (!m_deferPromotion)
    {
        GCScan::GcPromotionsGranted(generation, max_generation, &sc);
#ifdef FEATURE_PREMORTEM_FINALIZATION
        m_finalize.UpdatePromotedGenerations(generation, TRUE);
#endif
    }
    GCScan::GcRuntimeStructuresValid(TRUE);
    EndCollection();
    if (verify & GCConfig::HEAPVERIFY_GC)
        VerifyHeap(true);
    GCToEEInterface::GcDone(generation);
    GCToEEInterface::DiagGCEnd(m_count, generation, reason, false);
    GCToEEInterface::RestartEE(true);
#ifdef FEATURE_PREMORTEM_FINALIZATION
    GCToEEInterface::EnableFinalization(haveFinalizers || m_extraWork);
#endif
}
