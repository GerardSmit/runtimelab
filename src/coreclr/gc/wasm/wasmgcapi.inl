// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

int WasmGCHeap::StartNoGCRegion(uint64_t total, bool lohSizeKnown, uint64_t lohSize, bool disallowGC)
{
    if (m_noGc)
        return start_no_gc_in_progress;
    // Like the workstation heap, an unknown split allows the whole size
    // for both small and large objects.
    uint64_t soh = lohSizeKnown ? total - lohSize : total;
    uint64_t loh = lohSizeKnown ? lohSize : total;
    if (soh + loh > m_available || soh + loh > INT32_MAX)
        return start_no_gc_too_large;

    // Create the blocks for small objects now. A context retires when the
    // next object does not fit, which can leave up to a third of a block
    // unused, so allow half again as much. Allocations in the region
    // prefer these empty blocks. Large objects get a malloc reserve, which
    // each of their allocations hands back right before it allocates.
    size_t blocks = (size_t)((soh + soh / 2) / Capacity) + 1;
    size_t reserve = loh ? (size_t)(loh + loh / 8) + BlockSize : 0;
    for (bool collected = false;; collected = true)
    {
        size_t created = 0;
        while (created < blocks && NewBlock(0, false))
            ++created;
        if (created == blocks && reserve)
            m_noGcReserve = malloc(reserve);
        if (created == blocks && (!reserve || m_noGcReserve))
            break;
        // Blocks created so far stay empty and are kept or freed by the
        // next sweep like any other empty block.
        if (disallowGC || collected)
            return start_no_gc_no_memory;
        Collect(reason_induced);
    }

    m_noGcReserveBytes = reserve;
    m_noGc = true;
    m_noGcStart = Allocated();
    m_noGcBudget = soh + loh;
    m_noGcSohEnd = SmallAllocated() + soh;
    m_noGcLohEnd = m_uohAllocated + loh;
    m_noGcStatus = end_no_gc_success;
    return start_no_gc_success;
}

bool WasmGCHeap::ExceedsNoGCBudget(bool, size_t bytes) const
{
    return bytes >= LARGE_OBJECT_SIZE ? m_uohAllocated + bytes > m_noGcLohEnd :
                                        SmallAllocated() + bytes > m_noGcSohEnd;
}

void WasmGCHeap::ReleaseNoGCReserve()
{
    free(m_noGcReserve);
    m_noGcReserve = nullptr;
    m_noGcReserveBytes = 0;
}

void WasmGCHeap::ScheduleNoGCCallback(bool abandoned)
{
    // The finalizer runs the work item, which also frees an abandoned one.
    NoGCRegionCallbackFinalizerWorkItem* callback = m_noGcCallback;
    m_noGcCallback = nullptr;
    callback->abandoned = abandoned;
    if (!callback->scheduled)
    {
        callback->scheduled = true;
        callback->next = m_extraWork;
        m_extraWork = callback;
        GCToEEInterface::EnableFinalization(true);
    }
}

void WasmGCHeap::CheckNoGCCallback()
{
    if (m_noGcCallback && Allocated() >= m_noGcCallbackAt)
        ScheduleNoGCCallback(false);
}

void WasmGCHeap::LeaveNoGCRegion(int status)
{
    if (m_noGcCallback)
        ScheduleNoGCCallback(true);
    ReleaseNoGCReserve();
    m_noGc = false;
    m_noGcStatus = status;
}

int WasmGCHeap::EndNoGCRegion()
{
    if (m_noGc)
    {
        bool exceeded = SmallAllocated() > m_noGcSohEnd || m_uohAllocated > m_noGcLohEnd;
        LeaveNoGCRegion(exceeded ? end_no_gc_alloc_exceeded : end_no_gc_success);
    }
    int status = m_noGcStatus;
    m_noGcStatus = end_no_gc_not_in_progress;
    return status;
}

enable_no_gc_region_callback_status WasmGCHeap::EnableNoGCRegionCallback(NoGCRegionCallbackFinalizerWorkItem* callback,
                                                                       uint64_t totalSize)
{
    if (!m_noGc)
        return not_started;
    if (m_noGcCallback)
        return already_registered;
    if (totalSize > m_noGcBudget || Allocated() - m_noGcStart >= totalSize)
        return insufficient_budget;
    m_noGcCallback = callback;
    m_noGcCallbackAt = m_noGcStart + totalSize;
    return succeed;
}

int WasmGCHeap::RefreshMemoryLimit()
{
    if (GCConfig::GetGCTotalPhysicalMemory() != 0)
        return refresh_success;
    GCConfig::RefreshHeapHardLimitSettings();
    // This heap has no hard limits. Without one only the physical limit
    // is refreshed, which is what memory load and GC info report.
    if (GCConfig::GetGCHeapHardLimit() || GCConfig::GetGCHeapHardLimitPercent() ||
        GCConfig::GetGCHeapHardLimitSOH() || GCConfig::GetGCHeapHardLimitSOHPercent() ||
        GCConfig::GetGCHeapHardLimitLOH() || GCConfig::GetGCHeapHardLimitLOHPercent() ||
        GCConfig::GetGCHeapHardLimitPOH() || GCConfig::GetGCHeapHardLimitPOHPercent())
        return refresh_hard_limit_invalid;
    m_available = GCToOSInterface::GetPhysicalMemoryLimit();
    return refresh_success;
}

bool WasmGCHeap::RegisterForFullGCNotification(uint32_t gen2Percentage, uint32_t)
{
    m_fullGcNotify = true;
    m_fullGcCancelled = false;
    m_fullGcPercent = gen2Percentage;
    m_fullGcSeen = m_counts[max_generation];
    return true;
}

bool WasmGCHeap::CancelFullGCNotification()
{
    m_fullGcNotify = false;
    m_fullGcCancelled = true;
    return true;
}

// The only thread cannot wait for itself, so a wait reports the current
// state at once: success, or a timeout when nothing happened yet.
int WasmGCHeap::WaitForFullGCApproach(int)
{
    if (!m_fullGcNotify)
        return m_fullGcCancelled ? wait_full_gc_cancelled : wait_full_gc_na;
    // A full pass is near once the allocations since the last one have
    // used all but gen2Percentage of the interval between full passes.
    uint64_t since = Allocated() - m_lastFullAt;
    return since * 100 >= m_fullInterval * (100 - m_fullGcPercent) ? wait_full_gc_success : wait_full_gc_timeout;
}

int WasmGCHeap::WaitForFullGCComplete(int)
{
    if (!m_fullGcNotify)
        return m_fullGcCancelled ? wait_full_gc_cancelled : wait_full_gc_na;
    if (m_counts[max_generation] == m_fullGcSeen)
        return wait_full_gc_timeout;
    m_fullGcSeen = m_counts[max_generation];
    return wait_full_gc_success;
}

bool WasmGCHeap::RegisterForFinalization(int, Object* obj)
{
    // SuppressFinalize leaves the entry on the queue until the next scan.
    // Re-registering before that scan only needs to undo the suppression.
    if (obj->GetHeader()->GetBits() & BIT_SBLK_FINALIZER_RUN)
    {
        obj->GetHeader()->ClrBit(BIT_SBLK_FINALIZER_RUN);
        return true;
    }

    // A nursery pass only scans the queue segments of the generations it
    // collects, so the entry must not be older than the object.
    unsigned generation = WhichGeneration(obj);
    return m_finalize.RegisterForFinalization(generation <= max_generation ? generation : 0, obj);
}

// The queue walk of CFinalize::ScanForFinalization, which also updates the
// workstation heap's settings and so needs a gc_heap.
bool WasmGCHeap::ScanForFinalization(unsigned generation)
{
    CFinalize& queue = m_finalize;
    queue.m_PromotedCount = 0;
    auto segment = [](unsigned gen) { return (unsigned)(total_generation_count - gen - 1); };
    for (unsigned seg = segment(generation); seg <= segment(0); seg++)
    {
        Object** first = queue.SegQueue(seg);
        for (Object** i = queue.SegQueueLimit(seg) - 1; i >= first; i--)
        {
            Object* obj = *i;
            if (IsPromoted(obj))
                continue;
            if (GCToEEInterface::EagerFinalized(obj))
                queue.MoveItem(i, seg, CFinalize::FreeListSeg);
            else if (obj->GetHeader()->GetBits() & BIT_SBLK_FINALIZER_RUN)
            {
                // Suppressed. Clear the bit so that a resurrected object
                // that registers again gets its finalizer run.
                queue.MoveItem(i, seg, CFinalize::FreeListSeg);
                obj->GetHeader()->ClrBit(BIT_SBLK_FINALIZER_RUN);
            }
            else
            {
                queue.m_PromotedCount++;
                queue.MoveItem(i, seg, method_table(obj)->HasCriticalFinalizer() ? CFinalize::CriticalFinalizerListSeg
                                                                                 : CFinalize::FinalizerListSeg);
            }
        }
    }
    bool found = !queue.IsSegEmpty(CFinalize::FinalizerListSeg) || !queue.IsSegEmpty(CFinalize::CriticalFinalizerListSeg);
    if (found)
        queue.GcScanRoots(Promote, 0, nullptr);
    return found;
}

segment_handle WasmGCHeap::RegisterFrozenSegment(segment_info* info)
{
    // The runtime owns the underlying memory, including the frozen objects
    // embedded in the binary. Only the range descriptor belongs to this heap.
    auto* base = static_cast<uint8_t*>(info->pvMem);
    Frozen* range = new (nothrow) Frozen{m_frozen, base + info->ibFirstObject, base + info->ibAllocated};
    if (range != nullptr)
        m_frozen = range;
    return reinterpret_cast<segment_handle>(range);
}

void WasmGCHeap::UnregisterFrozenSegment(segment_handle handle)
{
    Frozen** link = &m_frozen;
    while (*link != nullptr)
    {
        Frozen* range = *link;
        if (range == reinterpret_cast<Frozen*>(handle))
        {
            *link = range->next;
            delete range;
            return;
        }
        link = &range->next;
    }
}

void WasmGCHeap::UpdateFrozenSegment(segment_handle handle, uint8_t* end, uint8_t*)
{
    reinterpret_cast<Frozen*>(handle)->end = end;
}

bool WasmGCHeap::IsInFrozenSegment(Object* obj)
{
    auto* p = reinterpret_cast<uint8_t*>(obj);
    for (Frozen* range = m_frozen; range != nullptr; range = range->next)
        if (p >= range->first && p < range->end)
            return true;
    return false;
}

Object* WasmGCHeap::NextObj(Object* object)
{
    auto* p = reinterpret_cast<uint8_t*>(object);
    Block* block = Find(p);
    if (block != nullptr)
    {
        for (p = WalkNext(p); p < block->end; p = WalkNext(p))
            if (!header(p)->IsFree())
                return reinterpret_cast<Object*>(p);
    }
    return nullptr;
}

unsigned WasmGCHeap::GetGenerationWithRange(Object* obj, uint8_t** begin, uint8_t** end, uint8_t** reserved)
{
    auto* p = reinterpret_cast<uint8_t*>(obj);
    Block* block = Find(p);
    if (block != nullptr)
    {
        *begin = block->first;
        *reserved = *end = block->end;
        return WhichGeneration(obj);
    }

    *begin = *end = *reserved = nullptr;
    for (Frozen* range = m_frozen; range != nullptr; range = range->next)
    {
        if (p >= range->first && p < range->end)
        {
            *begin = range->first;
            *reserved = *end = range->end;
            break;
        }
    }
    return INT32_MAX;
}

void WasmGCHeap::DiagWalkObject(Object* obj, walk_fn fn, void* context)
{
    auto* p = reinterpret_cast<uint8_t*>(obj);
    if (p != nullptr)
    {
        go_through_object_cl(method_table(p), p, size(p), slot, {
            if (*slot && !fn(reinterpret_cast<Object*>(*slot), context))
                return;
        });
    }
}

void WasmGCHeap::DiagWalkObject2(Object* obj, walk_fn2 fn, void* context)
{
    // ObjectReferenceCallback receives the root and the address of each reference.
    auto* p = reinterpret_cast<uint8_t*>(obj);
    if (p != nullptr)
    {
        go_through_object_cl(method_table(p), p, size(p), slot, {
            if (*slot && !fn(obj, slot, context))
                return;
        });
    }
}

void WasmGCHeap::DiagWalkHeap(walk_fn fn, void* context, int generation, bool large)
{
    for (Block* block = m_blocks; block != nullptr; block = block->next)
    {
        for (uint8_t* p = block->first; p < block->end; p = WalkNext(p))
        {
            if (!header(p)->IsFree() && Age(block, p) <= (unsigned)generation &&
                (large || ObjectSize(p) < LARGE_OBJECT_SIZE) &&
                !fn(reinterpret_cast<Object*>(p), context))
                return;
        }
    }
    for (Frozen* range = m_frozen; range != nullptr; range = range->next)
    {
        for (uint8_t* p = range->first; p < range->end; p += ObjectSize(p))
            if (!header(p)->IsFree() && !fn(reinterpret_cast<Object*>(p), context))
                return;
    }
}

void WasmGCHeap::DiagDescrGenerations(gen_walk_fn fn, void* context)
{
    for (Block* block = m_blocks; block != nullptr; block = block->next)
        fn(context, max_generation, block->first, block->end, block->end);
}

uint32_t WasmGCHeap::GetMemoryLoad()
{
    if (m_available == 0)
        return 0;
    if (m_lastLoad >= m_available)
        return 100;
    return static_cast<uint32_t>(m_lastLoad * 100 / m_available);
}

int WasmGCHeap::GetLastGCPercentTimeInGC()
{
    uint64_t end = m_lastStart + m_lastPause;
    return end > m_started ? static_cast<int>(m_pauseTotal * 100 / (end - m_started)) : 0;
}

void WasmGCHeap::GetMemoryInfo(uint64_t* highMemLoadThresholdBytes, uint64_t* totalAvailableMemoryBytes,
                               uint64_t* lastRecordedMemLoadBytes, uint64_t* lastRecordedHeapSizeBytes,
                               uint64_t* lastRecordedFragmentationBytes, uint64_t* totalCommittedBytes,
                               uint64_t* promotedBytes, uint64_t* pinnedObjectCount, uint64_t* finalizationPendingCount,
                               uint64_t* index, uint32_t* generation, uint32_t* pauseTimePct,
                               bool* isCompaction, bool* isConcurrent, uint64_t* genInfoRaw, uint64_t* pauseInfoRaw,
                               int kind)
{
    Snapshot empty = {};
    const Snapshot& info = kind == gc_kind_full_blocking ? m_full :
                           kind == gc_kind_ephemeral ? m_young :
                           kind == gc_kind_any ? Current() : empty;
    *highMemLoadThresholdBytes = m_available * 9 / 10;
    *totalAvailableMemoryBytes = m_available;
    *lastRecordedMemLoadBytes = info.load;
    *totalCommittedBytes = info.committed;
    *lastRecordedHeapSizeBytes = info.capacity;
    *lastRecordedFragmentationBytes = info.capacity - info.live;
    *promotedBytes = info.promoted;
    *pinnedObjectCount = info.pins;
    *finalizationPendingCount = info.finalizers;
    *index = info.index;
    *generation = info.generation;
    *isCompaction = *isConcurrent = false;
    *pauseTimePct = info.pausePercent;
    memset(genInfoRaw, 0, total_generation_count * 4 * sizeof(uint64_t));
    for (unsigned gen = 0; gen <= max_generation; ++gen)
    {
        genInfoRaw[gen * 4] = info.before[gen];
        genInfoRaw[gen * 4 + 2] = info.after[gen];
    }
    // Free space in mixed-age blocks is used to allocate Gen0 objects.
    genInfoRaw[0] += info.beforeFree;
    genInfoRaw[1] = info.beforeFree;
    genInfoRaw[2] += *lastRecordedFragmentationBytes;
    genInfoRaw[3] = *lastRecordedFragmentationBytes;
    pauseInfoRaw[0] = info.pause * 10;
    pauseInfoRaw[1] = 0;
}
