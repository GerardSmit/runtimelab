// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

void WasmGCHeap::Promote(Object** slot, ScanContext* sc, uint32_t flags)
{
    UNREFERENCED_PARAMETER(sc);
    auto* heap = static_cast<WasmGCHeap*>(g_theGCHeap);
    heap->Mark(*slot, flags);
}

void WasmGCHeap::Suspend()
{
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
}

void WasmGCHeap::ScanStrongRoots(ScanContext& sc, promote_func* promote)
{
    sc.thread_number = 0;
    sc.thread_count = 1;
    sc.promotion = true;
#ifdef FEATURE_SIZED_REF_HANDLES
    if (GCToEEInterface::GetTotalNumSizedRefHandles() != 0)
        GCScan::GcScanSizedRefs(promote, m_condemned, max_generation, &sc);
#endif
    GCScan::GcScanRoots(promote, m_condemned, max_generation, &sc);
#ifdef FEATURE_PREMORTEM_FINALIZATION
    m_finalize.GcScanRoots(promote, 0, &sc);
#endif
    GCScan::GcScanHandles(promote, m_condemned, max_generation, &sc);
}

void WasmGCHeap::Collect(gc_reason reason, unsigned generation, FrameBudget* budget)
{
    if (!budget)
    {
        if (m_noGc)
            LeaveNoGCRegion(is_induced(reason) ? end_no_gc_induced : end_no_gc_alloc_exceeded);
        InterruptFrame();
        Suspend();
    }

    int verify = GCConfig::GetHeapVerifyLevel();
    if ((verify & GCConfig::HEAPVERIFY_GC) && !(verify & GCConfig::HEAPVERIFY_POST_GC_ONLY))
        VerifyHeap(false);

    ++m_count;
    m_condemned = generation;
    // Give transient survivors another chance to die in the nursery.
    // Promote at least once every sixteen passes and on explicit requests.
    m_deferPromotion = !budget && generation == 0 && reason == reason_alloc_soh &&
                       m_trackWrites && m_deferred < 15 && m_genBytes[0] <= m_budget / 32;
    BeginCollection(budget != nullptr);
    if (budget)
    {
        // The premark already visited older cards. Revisit only stores
        // made while the mutator ran between slices.
        for (size_t i = (size_t)m_low / CardSize; i <= ((size_t)m_high - 1) / CardSize; ++i)
            m_cards[i] = m_cards[i] == 0xff ? 0xff : 0;
    }
    m_marking = false;
    GCToEEInterface::DiagGCStart(generation, is_induced(reason));
    GCToEEInterface::GcStartWork(generation, max_generation);

    ScanContext sc;
    GCToEEInterface::BeforeGcScanRoots(generation, false, false);
    if (generation < max_generation)
        ScanOlderBlocks(budget != nullptr);
    if (budget)
        RescanDirty();

    // The handle tables and the finalization queue are aged like on the
    // workstation heap, so a nursery pass only scans entries that can
    // refer to the generations it collects. The heap also filters out
    // older targets itself.
    ScanStrongRoots(sc, Promote);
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
    bool done = Sweep(reason, budget);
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
    if (budget)
    {
        // All pre-existing Gen0 survivors promote, including in the
        // unswept suffix. Track new Gen0 stores from this point forward.
        m_collectedAt = m_totalAllocated;
        m_live = m_collecting.before[0] + m_collecting.before[1] + m_collecting.before[2];
        m_unusable = m_reusedOldBytes = 0;
        m_trackWrites = true;
        m_youngLow = m_youngHigh = MAX_PTR;
        memset(m_cards, 0, ((size_t)m_high - 1) / CardSize + 1);
        PublishYoungRange();
    }
    if (done)
        EndCollection(budget != nullptr);
    else
        RecordSlice(m_lastStart);
    if (done && (verify & GCConfig::HEAPVERIFY_GC))
        VerifyHeap(true);
    GCToEEInterface::GcDone(generation);
    GCToEEInterface::DiagGCEnd(m_count, generation, reason, false);
    GCToEEInterface::RestartEE(true);
#ifdef FEATURE_PREMORTEM_FINALIZATION
    GCToEEInterface::EnableFinalization(haveFinalizers || m_extraWork);
#endif
}
