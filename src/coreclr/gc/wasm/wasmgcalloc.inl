// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

HRESULT WasmGCHeap::Initialize()
{
    g_gc_pFreeObjectMethodTable = GCToEEInterface::GetFreeObjectMethodTable();
    g_num_processors = 1;
    m_latency = (int)GCConfig::GetLatencyMode(pause_batch);
    m_available = GCToOSInterface::GetPhysicalMemoryLimit();
    m_started = GetHighPrecisionTimeStamp();
    if (!m_finalize.Initialize() || !NewBlock(0, false))
        return E_OUTOFMEMORY;

    GCConfig::SetConcurrentGC(false);
    GCScan::GcRuntimeStructuresValid(TRUE);
    return S_OK;
}

void WasmGCHeap::Shutdown()
{
#ifdef WASM_GC_BACKGROUND
    JoinWorker(true);
    free(m_snapshotDirectory);
    free(m_plans);
#endif
    ReleaseNoGCReserve();
    while (m_blocks)
    {
        Block* block = m_blocks;
        m_blocks = block->next;
        free(block);
    }
    while (m_frozen)
        UnregisterFrozenSegment((segment_handle)m_frozen);
    free(m_directory);
    free(m_cards);
}

void WasmGCHeap::PublishBounds(Block* block)
{
    if (m_low && block->first >= m_low && block->end <= m_high)
        return;

    // Conservative stack enumeration filters candidates using the EE bounds.
    // The directory checks holes inside the range, including released blocks.
    WriteBarrierParameters args = {};
    args.operation = m_low ? WriteBarrierOp::StompResize : WriteBarrierOp::Initialize;
    args.is_runtime_suspended = !m_low;
    args.requires_upper_bounds_check = true;
    args.lowest_address = m_low = m_low ? min(m_low, block->first) : block->first;
    args.highest_address = m_high = max(m_high, block->end);
    // Only Initialize reads these. There are no old objects at startup.
    args.ephemeral_low = MAX_PTR;
    args.ephemeral_high = MAX_PTR;
    args.card_table = (uint32_t*)m_cards;
    GCToEEInterface::StompWriteBarrier(&args);
}

WasmGCHeap::Block* WasmGCHeap::NewBlock(size_t bytes, bool bias)
{
    if (bytes > SIZE_MAX - SingleOffset)
        return nullptr;
    size_t length = bytes ? max(Stride, SingleOffset + bytes) : BlockSize;
    assert(length >= Stride);
    void* storage = malloc(length);
    if (!storage)
        return nullptr;
    // Both the directory and the block bounds need a representable end.
    if ((uintptr_t)storage > SIZE_MAX - length)
    {
        free(storage);
        return nullptr;
    }

    // Each interval belongs to the allocation containing its last byte.
    // Reserve a slot for the final partial interval too. Its lookup may
    // need to step back to the last complete interval in this allocation.
    size_t startIndex = (size_t)storage / Stride;
    size_t endIndex = ((size_t)storage + length) / Stride;
    if (endIndex >= m_slots)
    {
        size_t capacity = min(MaxSlots, max(endIndex + 1, max((size_t)128, m_slots * 2)));
        auto** directory = (Block**)realloc(m_directory, capacity * sizeof(Block*));
        if (!directory)
        {
            free(storage);
            return nullptr;
        }
        memset(directory + m_slots, 0, (capacity - m_slots) * sizeof(Block*));
        m_directory = directory;
        m_slots = capacity;
    }

    // The object pointer follows its sync word. Bias aligns the payload of
    // boxed 64-bit values. The rounded-up stride may include unused storage.
    uint8_t* first = (uint8_t*)storage + (bytes ? SingleOffset : DataOffset) - (bias ? WordBytes : 0);
    uint8_t* end = first + (bytes ? bytes : Capacity);
    // Grow only for the published range. Otherwise padding could move the
    // table without extending the bounds and notifying the write barrier.
    size_t required = ((size_t)end - 1) / CardSize + 1;
    if (required > m_cardBytes)
    {
        size_t capacity = min(MaxCardBytes, max(required, max((size_t)4096, m_cardBytes * 2)));
        auto* cards = (uint8_t*)realloc(m_cards, capacity);
        if (!cards)
        {
            free(storage);
            return nullptr;
        }
        memset(cards + m_cardBytes, 0, capacity - m_cardBytes);
        m_cards = cards;
        m_cardBytes = capacity;
    }

    Block* block = bytes ? new (storage) Block{} : new (storage) SmallBlock{};
    block->bytes = length;
    block->dedicated = bytes != 0;
    block->first = first;
    block->end = end;
    block->next = m_blocks;
    // A resumed sweep owns the list as it stood at the final root scan.
    // Fresh allocations at the head must not be swept with it.
    if (m_sweepLink == &m_blocks)
        m_sweepLink = &block->next;
    m_blocks = block;
    m_committed += length;
    m_capacity += block->end - block->first;
    for (size_t i = startIndex; i < endIndex; ++i)
    {
        assert(!m_directory[i]);
        m_directory[i] = block;
    }
    PublishBounds(block);
    if (!bytes)
        AddHole(Small(block), block->first, Capacity);
    return block;
}

inline WasmGCHeap::Block* WasmGCHeap::Find(uint8_t* p) const
{
    size_t index = (size_t)p / Stride;
#ifdef WASM_GC_HELPER
    Block** directory = m_snapshotDirectory;
    size_t slots = m_snapshotSlots;
#else
    Block** directory = m_directory;
    size_t slots = m_slots;
#endif
    if (index >= slots)
        return nullptr;
    // A subsequent allocation may own the last byte of this interval.
    // Compare its address before touching a potentially unrelated header.
    Block* block = directory[index];
    if (index && (!block || p < (uint8_t*)block))
        block = directory[index - 1];
    return block && block->Contains(p) ? block : nullptr;
}

void WasmGCHeap::AddHole(SmallBlock* block, uint8_t* start, size_t length)
{
    if (length == 0)
        return;
    assert(length >= MinObject && length <= Capacity);
    header(start)->SetFree(length);

    // Keep an extra bin for empty blocks. Using those first avoids turning
    // blocks of cold, mature objects into mixed blocks on every young pass.
    unsigned bin = length == Capacity ? BinCount - 1 : Bin(length);
    if (!block->holes[bin])
    {
        block->nextFree[bin] = m_free[bin];
        m_free[bin] = block;
        m_bins |= 1u << bin;
    }
    NextHole(start) = block->holes[bin];
    block->holes[bin] = start;
}

inline void WasmGCHeap::UnlinkHole(SmallBlock** owner, uint8_t** link, unsigned bin)
{
    SmallBlock* block = *owner;
    *link = NextHole(*link);
    if (!block->holes[bin])
    {
        *owner = block->nextFree[bin];
        if (!m_free[bin])
            m_bins &= ~(1u << bin);
    }
}

WasmGCHeap::Work WasmGCHeap::TakeHole(size_t bytes, bool align8, bool bias, unsigned maxProbes)
{
    // Prefer empty blocks, then a matching slot. Leave short, poorly
    // fitting runs for a matching request or a last attempt before OOM.
    unsigned first = Bin(bytes);
    unsigned limit = maxProbes == UINT_MAX ? first : max(first, Bin(MinHole));
    uint32_t bins = m_bins & ((~0u << limit) | (1u << first));
    constexpr unsigned empty = BinCount - 1;
    while (bins)
    {
        unsigned bin = (bins & (1u << empty)) ? empty :
                       (bins & (1u << first)) ? first : 31u - __builtin_clz(bins);
        SmallBlock** owner = &m_free[bin];
        unsigned probes = 0;
        while (*owner && probes < maxProbes)
        {
            SmallBlock* block = *owner;
            uint8_t** link = &block->holes[bin];
            assert(*link);
            while (*link && probes++ < maxProbes)
            {
                uint8_t* p = *link;
                size_t needed = bytes + (align8 && Bias(p) != bias ? MinObject : 0);
                size_t length = unused_array_size(p);
                if (length == needed || length >= needed + MinObject)
                {
                    UnlinkHole(owner, link, bin);
                    return {p, block};
                }
                link = &NextHole(p);
            }
            owner = &block->nextFree[bin];
        }
        bins &= ~(1u << bin);
    }
    return {};
}

// Gen0 objects are only allocated in blocks added to the young range, so
// the write barrier can skip stores of references to any other block.
void WasmGCHeap::AddYoungBlock(Block* block)
{
    if (block->first >= m_youngLow && block->end <= m_youngHigh)
        return;
    if (m_youngLow == MAX_PTR)
    {
        m_youngLow = block->first;
        m_youngHigh = block->end;
    }
    else
    {
        m_youngLow = min(m_youngLow, block->first);
        m_youngHigh = max(m_youngHigh, block->end);
    }
    if (m_trackWrites)
        PublishYoungRange();
}

void WasmGCHeap::ResetYoungRange()
{
    // Every block with Gen0 objects took part in the sweep. A small block
    // that kept no objects has an empty layout and needs no cards.
    m_youngLow = m_youngHigh = MAX_PTR;
    for (Block* block = m_blocks; block; block = block->next)
    {
        if (block->youngest == 0 && (block->dedicated || Small(block)->denseBytes))
            AddYoungBlock(block);
    }
}

void WasmGCHeap::PublishYoungRange()
{
    // There is a single mutator, and it is either suspended or inside the
    // allocator. The barrier reads both bounds on every reference store.
    WriteBarrierParameters args = {};
    args.operation = WriteBarrierOp::StompEphemeral;
    args.is_runtime_suspended = true;
    bool all = m_marking && m_condemned == max_generation;
    args.ephemeral_low = all ? (uint8_t*)1 : m_trackWrites ? m_youngLow : MAX_PTR;
    args.ephemeral_high = all || !m_trackWrites ? MAX_PTR : m_youngHigh;
    GCToEEInterface::StompWriteBarrier(&args);
}

void WasmGCHeap::FixAllocContext(gc_alloc_context* ac, void* arg, void*)
{
    // Like the workstation heap, only a collection (non-null arg) takes the
    // unused bytes back out of the counters. A detaching thread does it in
    // the EE instead.
    RetireContext(ac, arg != nullptr);
}

void WasmGCHeap::RetireContext(gc_alloc_context* ac, bool unused)
{
    if (!ac->alloc_ptr)
        return;
    if (unused)
    {
        size_t left = ac->alloc_limit - ac->alloc_ptr;
        ac->alloc_bytes -= left;
        m_totalAllocated -= left;
    }
    // An exact fit consumes the entire run. Otherwise even the shortest
    // unused suffix has room for a walkable free-object header.
    size_t remainder = m_contextEnd - ac->alloc_ptr;
    m_contextEnd = nullptr;
    // Include unusable tails in the collection budget, but keep the
    // application's allocation counters independent of fragmentation.
    if (remainder && remainder < MinHole)
    {
        m_unusable += remainder;
        header(ac->alloc_ptr)->SetFree(remainder);
    }
    else if (remainder)
        AddHole(Small(Find(ac->alloc_ptr)), ac->alloc_ptr, remainder);
    ac->alloc_ptr = ac->alloc_limit = nullptr;
}

bool WasmGCHeap::ExpandContext(gc_alloc_context* ac, size_t needed)
{
    if (!m_contextEnd)
        return false;
    size_t room = m_contextEnd - ac->alloc_ptr;
    if (room < needed || (room != needed && room - needed < MinObject))
        return false;
    // Only the allocation that consumes the entire remainder may use
    // the reserved header. The caller advances alloc_ptr immediately.
    size_t available = m_contextEnd - ac->alloc_limit - (room == needed ? 0 : MinObject);
    // A block-sized clear evicts the beginning of the run from a typical
    // L1 cache before the allocator writes its first object header.
    size_t extend = min(available, max(needed, (size_t)(24 * 1024)));
    memset(ac->alloc_limit - plug_skew, 0, extend);
    ac->alloc_limit += extend;
    ac->alloc_bytes += extend;
    m_totalAllocated += extend;
    return true;
}

void WasmGCHeap::StartContext(gc_alloc_context* ac, Work hole, size_t needed)
{
    uint8_t* object = hole.object;
    // The first allocation into an old block makes it mixed. Count it
    // even in Batch mode so a switch to LowLatency takes effect at once.
    if (hole.owner->youngest != 0)
        m_reusedOldBytes += BlockSize;
    hole.owner->youngest = 0;
    Small(hole.owner)->indexed = 0;
    AddYoungBlock(hole.owner);
    m_contextEnd = object + unused_array_size(object);
    ac->alloc_limit = ac->alloc_ptr = object;
    bool expanded = ExpandContext(ac, needed);
    assert(expanded);
}

Object* WasmGCHeap::FinishAllocation(uint8_t* object, size_t bytes, uint32_t flags)
{
    // Like the large and pinned object heaps, objects of at least
    // LARGE_OBJECT_SIZE and explicitly pinned ones start in Gen2. This
    // includes small pinned arrays sharing a normal allocation block.
    bool old = (flags & GC_ALLOC_USER_OLD_HEAP) || bytes >= LARGE_OBJECT_SIZE;
    if ((flags & GC_ALLOC_FINALIZE) &&
        !m_finalize.RegisterForFinalization(old ? max_generation : 0, (Object*)object, bytes))
        return nullptr;
    if (old)
    {
        Block* block = Find(object);
        block->oldest = max_generation;
        if (block->dedicated)
            block->youngest = max_generation;
        else
            Small(block)->age.Set(object - block->first, max_generation);
        m_newOldBytes += bytes;
    }
    if (m_noGc)
        CheckNoGCCallback();
    return (Object*)object;
}

bool WasmGCHeap::PreferFullCollection() const
{
    // A nursery cannot reclaim direct-to-old allocations. If they used
    // most of the budget, counting them all as survivors would also
    // inflate the next budget and postpone reclaiming them again.
    if (m_newOldBytes > m_budget / 2)
        return true;

    // ScanOlderBlocks walks every object in a mixed block, including
    // dead objects. When most of the heap became mixed and those blocks
    // alone span twice the last live size, it can be cheaper to trace
    // the reachable graph. Use bytes as a proxy for work because some
    // Wasm hosts do not advance their clock while guest code is running.
    return m_reusedOldBytes > m_committed / 2 && m_reusedOldBytes / 2 > m_live;
}

bool WasmGCHeap::UseNursery() const
{
    return m_trackWrites && m_live < m_lastFullLive + 2 * 1024 * 1024 &&
           m_committed < m_full.committed + m_budget + 2 * 1024 * 1024 &&
           m_totalAllocated - m_lastFullAt < m_fullInterval &&
           (m_latency != pause_low_latency || !PreferFullCollection());
}

Object* WasmGCHeap::Alloc(gc_alloc_context* ac, size_t bytes, uint32_t flags)
{
    assert(bytes >= MinObject && bytes == Align(bytes));
    bool align8 = (flags & (GC_ALLOC_ALIGN8 | GC_ALLOC_USER_OLD_HEAP)) != 0;
    bool bias = align8 && (flags & GC_ALLOC_ALIGN8_BIAS);
    // Objects bigger than half a block get their own allocation. In a no-GC
    // region, everything that fits a block uses the blocks created for it.
    bool dedicated = bytes > (m_noGc ? Capacity : Capacity / 2);
    if (!dedicated && ac->alloc_ptr)
    {
        // Finalizable and explicitly aligned allocations can reach the slow
        // path with ample space remaining in the current allocation context.
        uint8_t* p = ac->alloc_ptr;
        bool pad = align8 && (((size_t)p & 7) != (bias ? 4u : 0u));
        size_t needed = bytes + (pad ? MinObject : 0);
        if ((size_t)(ac->alloc_limit - p) >= needed || ExpandContext(ac, needed))
        {
            if (pad)
            {
                header(p)->SetFree(MinObject);
                p += MinObject;
            }
            ac->alloc_ptr = p + bytes;
            return FinishAllocation(p, bytes, flags);
        }
        RetireContext(ac, true);
    }

    // Let an active cycle finish even at high allocation rates. If the
    // host stops yielding frames, one extra half-budget is the limit.
    uint64_t limit = m_budget + (m_marking || m_sweepLink ? m_budget / 2 : 0);
    bool collected = m_noGc ? ExceedsNoGCBudget(dedicated, bytes) :
                              m_totalAllocated - m_collectedAt + m_unusable + bytes > limit;
    if (collected)
    {
        // A nursery is profitable when a substantial graph would otherwise
        // be retraced. Bound the tenure of dead objects by both growth and
        // bytes allocated since the last full collection.
        InterruptFrame();
        bool nursery = !dedicated && !m_noGc && UseNursery();
        Collect(dedicated ? reason_alloc_loh : reason_alloc_soh, nursery ? 0 : max_generation);
        collected = !nursery;
    }

    uint8_t* object;
    if (dedicated)
    {
        // Hand the no-GC reserve back to malloc so this block can use it.
        size_t reserve = m_noGcReserveBytes;
        ReleaseNoGCReserve();
        Block* block = NewBlock(bytes, bias);
        if (reserve && m_noGc)
        {
            m_noGcReserveBytes = block && block->bytes < reserve ? reserve - block->bytes : 0;
            m_noGcReserve = m_noGcReserveBytes ? malloc(m_noGcReserveBytes) : nullptr;
            if (!m_noGcReserve)
                m_noGcReserveBytes = 0;
        }
        if (!block && !collected)
        {
            Collect(reason_alloc_loh);
            block = NewBlock(bytes, bias);
        }
        if (!block)
            return nullptr;
        if (bytes < LARGE_OBJECT_SIZE)
            AddYoungBlock(block);

        object = block->first;
        // The EE only permits skipping payload initialization for arrays
        // without references. The sync word and header must always be clean.
        bool optional = (flags & GC_ALLOC_ZEROING_OPTIONAL) && !(flags & GC_ALLOC_CONTAINS_REF);
        memset(object - plug_skew, 0, optional ? MinObject : bytes);
        m_unusable += block->bytes - bytes;
        ac->alloc_bytes_uoh += bytes;
        m_totalAllocated += bytes;
        if (bytes >= LARGE_OBJECT_SIZE)
            m_uohAllocated += bytes;
    }
    else
    {
        // A fast refill may have already rejected the first eight slots.
        // Probe farther in the partially fitting bin before growing.
        Work hole = TakeHole(bytes, align8, bias, 32);
        if (!hole.object && !NewBlock(0, false))
        {
            if (!collected)
                Collect(reason_alloc_soh);
            // Exhaust the partially fitting bin before reporting OOM.
            hole = TakeHole(bytes, align8, bias, UINT_MAX);
            if (!hole.object && (collected || !NewBlock(0, false)))
                return nullptr;
        }
        if (!hole.object)
            hole = TakeHole(bytes, align8, bias);
        object = hole.object;
        assert(object);
        bool pad = align8 && Bias(object) != bias;
        StartContext(ac, hole, bytes + (pad ? MinObject : 0));
        if (pad)
        {
            header(object)->SetFree(MinObject);
            object += MinObject;
        }
        ac->alloc_ptr = object + bytes;
    }

    ++ac->alloc_count;
    return FinishAllocation(object, bytes, flags);
}

uint64_t WasmGCHeap::Allocated() const
{
    gc_alloc_context* ac = GCToEEInterface::GetAllocContext();
    return m_totalAllocated - (ac->alloc_ptr ? ac->alloc_limit - ac->alloc_ptr : 0);
}

size_t WasmGCHeap::GetTotalBytesInUse()
{
    return m_live + (size_t)(Allocated() - m_collectedAt);
}

uint8_t* WasmGCHeap::WalkNext(uint8_t* p)
{
    uint8_t* next = p + ObjectSize(p);
    if (!m_inProgress)
    {
        gc_alloc_context* ac = GCToEEInterface::GetAllocContext();
        if (ac && next == ac->alloc_ptr)
            next = m_contextEnd;
    }
    return next;
}

// Fill a restart index only as far as the conservative root walk or dirty
// card scan actually needs. An entry names the object straddling a 1 KiB
// boundary relative to the payload. Free objects count as walkable spans.
uint8_t* WasmGCHeap::Locate(Block* owner, uint8_t* candidate)
{
    assert(m_inProgress && owner->Contains(candidate));
    if (owner->dedicated)
        return owner->first;
    SmallBlock* block = Small(owner);
    size_t target = (candidate - block->first) / CardSize;
    uint8_t* p = block->first + block->starts[min(target, (size_t)block->indexed)];
    for (;;)
    {
        uint8_t* next = p + ObjectSize(p);
        while (block->indexed < target && block->first + (block->indexed + 1) * CardSize < next)
            block->starts[++block->indexed] = (uint16_t)(p - block->first);
        if (next > candidate)
            return p;
        p = next;
    }
}

Object* WasmGCHeap::GetContainingObject(void* ptr, bool)
{
    uint8_t* candidate = (uint8_t*)ptr;
    Block* block = Find(candidate);
    if (block)
    {
        if (m_inProgress)
        {
            uint8_t* p = Locate(block, candidate);
            return header(p)->IsFree() ? nullptr : (Object*)p;
        }
        // Conservative roots may point anywhere, including native allocations
        // between blocks or stale payloads inside a recycled range.
        for (uint8_t* p = block->first; p <= candidate; p = WalkNext(p))
        {
            if (candidate < p + ObjectSize(p))
                return header(p)->IsFree() ? nullptr : (Object*)p;
        }
    }
    return nullptr;
}

bool WasmGCHeap::IsHeapPointer(void* ptr, bool small)
{
    Block* block = Find((uint8_t*)ptr);
    return block && (!small || (size_t)(block->end - block->first) < LARGE_OBJECT_SIZE);
}

bool WasmGCHeap::IsPromoted(Object* obj)
{
    auto* p = (uint8_t*)obj;
    Block* block = Find(p);
    // Null, frozen and other external objects do not participate in this GC.
    return !block || Age(block, p) > m_condemned ||
           (block->dedicated ? block->marked : Small(block)->live.Test(block->Index(p)));
}

inline void WasmGCHeap::Trace(uint8_t* p, bool pin, Work& next, Block* hint)
{
    if (!p)
        return;
    Block* block = hint && hint->Contains(p) ? hint : Find(p);
    if (block)
        TraceInBlock(p, pin, next, block);
}

inline void WasmGCHeap::TraceInBlock(uint8_t* p, bool pin, Work& next, Block* block, bool wholeSmallBlock)
{
    assert(block->Contains(p));
    assert(!wholeSmallBlock || (!block->dedicated && block->oldest <= m_condemned));
    if (!wholeSmallBlock && m_condemned < max_generation && block->oldest > m_condemned &&
        (block->youngest > m_condemned || Age(block, p) > m_condemned))
        return;
    // Keep the flag out of the Wasm locals that span the bitmap update.
    auto isDedicated = [=]() { return !wholeSmallBlock && block->dedicated; };
    size_t index = block->Index(p);
    if (pin && !pinned(p))
    {
        set_pinned(p);
        ++m_pins;
        // Sweep must visit this object to remove the transient pin bit.
        if (!isDedicated())
        {
#ifdef WASM_GC_BACKGROUND
            // Keep blocks with transient pins on the owner thread.
            block->marked = true;
#endif
            Small(block)->denseCount = 0;
        }
    }
    if (isDedicated())
    {
        if (block->marked)
            return;
        block->marked = true;
    }
    else
    {
        SmallBlock* small = Small(block);
        Bitmap& live = small->live;
        if (!live.Set(index))
            return;
        ++small->markedCount;
    }
    if (header(p)->ContainsGCPointers())
    {
        // Follow one edge directly with its block, avoiding a second
        // directory lookup. Only branches of the graph need pending bits.
        if (!next.object)
        {
            next = {p, block};
            return;
        }
        if (isDedicated() || !Small(block)->live.groups)
        {
            block->pendingNext = m_pending;
            m_pending = block;
        }
        if (!isDedicated())
            Small(block)->live.Push(index);
    }
}

WasmGCHeap::Work WasmGCHeap::TraceSeries(uint8_t* p, size_t bytes)
{
    Work next = {};
    // The GC descriptor bounds one contiguous series of reference slots.
    // Equal adjacent references add no work after tracing the first slot.
    CGCDescSeries* series = header(p)->GetSlotMap()->GetHighestSeries();
    auto** slot = (uint8_t**)(p + series->GetSeriesOffset());
    auto** end = (uint8_t**)((uint8_t*)slot + (series->GetSeriesSize() + bytes));
    // Cache only small blocks whose objects all participate in this pass.
    // An unsigned range check misses in both directions and also misses
    // the empty cache. A hit needs no age or dedicated-object check.
    Block* block = nullptr;
    uintptr_t base = 0;
    size_t length = 0;
    while (slot < end)
    {
        uint8_t* target = *slot++;
        if (target)
        {
            if ((uintptr_t)target - base < length)
                TraceInBlock(target, false, next, block, true);
            else if (Block* owner = Find(target))
            {
                if (!owner->dedicated && owner->oldest <= m_condemned)
                {
                    block = owner;
                    base = (uintptr_t)block->first;
                    length = Capacity;
                    TraceInBlock(target, false, next, block, true);
                }
                else
                    TraceInBlock(target, false, next, owner);
            }
        }
        // Consume a pair inline. Short runs otherwise pay for an entire
        // group of loads just to find a mismatch in the next slot.
        if (slot < end && *slot == target)
        {
            ++slot;
            if (slot < end && *slot == target)
                slot = SkipEqualSlots(slot, end, target);
        }
    }
    return next;
}

void WasmGCHeap::Mark(Object* obj, uint32_t flags, Block* hint)
{
    if (flags & GC_CALL_INTERIOR)
        obj = GetContainingObject(obj, true);
    Work next = {};
    Trace((uint8_t*)obj, (flags & GC_CALL_PINNED) != 0, next, hint);

    // Remove the page before tracing its last entry. A back edge to another
    // object in this page can then enqueue it again without losing work.
    while (next.object || m_pending)
    {
        uint8_t* p = next.object;
        Block* block = next.owner;
        next.object = nullptr;
        if (!p)
        {
            block = m_pending;
            p = block->dedicated ? block->first : block->At(Small(block)->live.Pop());
            if (block->dedicated || !Small(block)->live.groups)
                m_pending = block->pendingNext;
        }
        size_t bytes = size(p);
        if (bytes >= 1024 && header(p)->GetSlotMap()->GetNumSeries() == 1)
        {
            // Return the first edge by value so the common per-object loop
            // can keep its own work item in Wasm locals.
            next = TraceSeries(p, bytes);
            continue;
        }
        go_through_object_nostart(method_table(p), p, bytes, slot, { Trace(*slot, false, next, block); });
    }
}

void WasmGCHeap::BeginCollection(bool frame)
{
    m_lastStart = GetHighPrecisionTimeStamp();
    Snapshot& info = m_collecting;
    info = {};
    m_genBytes[0] += (size_t)(m_totalAllocated - m_collectedAt) - m_newOldBytes;
    m_genBytes[max_generation] += m_newOldBytes;
    m_newOldBytes = 0;
    memcpy(info.before, m_genBytes, sizeof(m_genBytes));
    info.beforeFree = m_capacity - GetTotalBytesInUse();
    for (unsigned gen = 0; gen <= m_condemned; ++gen)
    {
        ++m_counts[gen];
        m_genBytes[gen] = 0;
    }
    m_live = m_pins = 0;
    if (m_condemned == max_generation || frame)
    {
        m_bins = 0;
        memset(m_free, 0, sizeof(m_free));
    }
    else
    {
        // Sweep only rebuilds bins for blocks participating in this pass.
        // Keep the remaining holes available without walking old objects.
        for (uint32_t bins = m_bins; bins; bins &= bins - 1)
        {
            unsigned bin = __builtin_ctz(bins);
            SmallBlock** link = &m_free[bin];
            while (*link)
            {
                if ((*link)->youngest <= m_condemned)
                    *link = (*link)->nextFree[bin];
                else
                    link = &(*link)->nextFree[bin];
            }
            if (!m_free[bin])
                m_bins &= ~(1u << bin);
        }
    }
}

void WasmGCHeap::ScanDirtyRun(Block* block, uint8_t* start, uint8_t* end)
{
    // Consecutive slots in a reference array often point into the same
    // mature block. Once verified it can be excluded for this whole run.
    Block* old = block->youngest ? block : nullptr;
    uint8_t* previous = nullptr;
    // Slots in a reference array can straddle many clean cards. Let the
    // descriptor walker seek to the first relevant slot, including for
    // arrays of structs, and stop at the first slot outside this run.
    for (uint8_t* p = Locate(block, start); p < end; p += ObjectSize(p))
    {
        if (header(p)->ContainsGCPointers() && (block->youngest || Age(block, p) != 0))
        {
            go_through_object(method_table(p), p, size(p), slot, start, true, end, {
                if ((uint8_t*)slot >= end)
                    return;
                uint8_t* target = *slot;
                if (target && target != previous)
                {
                    previous = target;
                    if (!old || !old->Contains(target))
                    {
                        Block* owner = Find(target);
                        if (owner && owner->youngest > 0)
                            old = owner;
                        else if (owner && m_marking)
                            TraceInBlock(target, false, m_next, owner);
                        else if (owner)
                            Mark((Object*)target, 0, owner);
                    }
                }
            });
        }
    }
}

void WasmGCHeap::ScanOlderBlocks(bool frame)
{
    // Every older reference to a nursery object was written since the last
    // promoting collection. Keep the corresponding cards until promotion.
    // An explicit Gen1 collection must also consider Gen2 -> Gen1 edges
    // created before the last card reset, so it scans all older blocks.
    for (Block* block = m_blocks; block; block = block->next)
    {
        if (block->oldest <= m_condemned)
            continue;
        // A dedicated block holds one object, already known to be older
        // than this collection. A pointer-free buffer has no edges to scan.
        if (block->dedicated && !header(block->first)->ContainsGCPointers())
            continue;
        size_t firstCard = (size_t)block->first / CardSize;
        size_t lastCard = ((size_t)block->end - 1) / CardSize;
        bool mixed = block->youngest <= m_condemned;
        if ((!mixed || frame) && m_trackWrites && m_condemned == 0)
        {
            size_t card = firstCard;
            while (card <= lastCard)
            {
                card = NextDirtyCard(m_cards, card, lastCard);
                if (card > lastCard)
                    break;
                uint8_t* start = card == firstCard ? block->first : (uint8_t*)(card * CardSize);
                while (card <= lastCard && m_cards[card])
                    ++card;
                uint8_t* end = card > lastCard ? block->end : (uint8_t*)(card * CardSize);
                ScanDirtyRun(block, start, end);
            }
            continue;
        }

        bool dirty = !m_trackWrites || m_condemned != 0 || NextDirtyCard(m_cards, firstCard, lastCard) <= lastCard;
        for (uint8_t* p = block->first; p < block->end; p += ObjectSize(p))
        {
            if (Age(block, p) <= m_condemned || header(p)->IsFree())
                continue;
            if (mixed && Small(block)->live.Set(block->Index(p)))
                ++Small(block)->markedCount;
            if (dirty)
            {
                go_through_object_cl(method_table(p), p, size(p), slot, { Mark((Object*)*slot, 0); });
            }
        }
    }
}

bool WasmGCHeap::Sweep(gc_reason reason, FrameBudget* budget)
{
#ifdef WASM_GC_BACKGROUND
    if (budget && !m_sweepLink && StartSweep())
        return false;
#endif
    // Keep hot blocks for small refills. A dedicated request cannot use
    // those holes, so return empty blocks to libc before trying to grow
    // linear memory or retrying a failed large allocation.
    uint64_t cacheLimit = reason == reason_alloc_loh ? 0 : m_budget + m_budget / 8;
    size_t cached = m_sweepLink ? m_cached : 0;
    Block** link = m_sweepLink ? m_sweepLink : &m_blocks;
    while (*link)
    {
        Block* owner = *link;
        if (budget && !budget->More(owner->dedicated ? 16 : 32 + Small(owner)->markedCount / 2))
        {
            m_cached = cached;
            m_sweepLink = link;
            return false;
        }
        assert(owner->dedicated || !Small(owner)->live.groups);
        if (owner->youngest > m_condemned)
        {
            // Frame sweeps detach every bin. Otherwise a mutator could
            // allocate into an unswept old block and make it look young.
            if ((budget || m_sweepLink) && !owner->dedicated)
            {
                SmallBlock* old = Small(owner);
                for (unsigned bin = 0; bin < BinCount; ++bin)
                {
                    if (old->holes[bin])
                    {
                        old->nextFree[bin] = m_free[bin];
                        m_free[bin] = old;
                        m_bins |= 1u << bin;
                    }
                }
            }
            link = &owner->next;
            continue;
        }
#ifdef WASM_GC_BACKGROUND
        if (ApplyPlan(owner))
        {
            link = &owner->next;
            continue;
        }
        if (!owner->dedicated)
            owner->marked = false;
#endif
        // Frame nursery passes only scanned dirty slots during remark.
        // Preserve the old objects in mixed blocks here, one block per
        // work unit, instead of walking every mixed block in that pause.
        if ((budget || m_sweepLink) && owner->oldest > m_condemned)
        {
            SmallBlock* mixed = Small(owner);
            for (uint8_t* p = owner->first; p < owner->end; p += ObjectSize(p))
            {
                if (!header(p)->IsFree() && Age(owner, p) > m_condemned && mixed->live.Set(owner->Index(p)))
                    ++mixed->markedCount;
            }
        }
        if (owner->dedicated && owner->marked)
        {
            owner->marked = false;
            if (pinned(owner->first))
                clear_pinned(owner->first);
            size_t bytes = owner->end - owner->first;
            if (!m_deferPromotion)
            {
                owner->youngest = owner->oldest = min(owner->oldest + 1u, (unsigned)max_generation);
                m_collecting.promoted += bytes;
            }
            m_genBytes[owner->oldest] += bytes;
            link = &owner->next;
            continue;
        }
        if (owner->dedicated || !Small(owner)->markedCount)
        {
            if (owner->dedicated || cached >= cacheLimit)
            {
                *link = owner->next;
                size_t startIndex = (size_t)owner / Stride;
                size_t endIndex = ((size_t)owner + owner->bytes) / Stride;
                memset(m_directory + startIndex, 0, (endIndex - startIndex) * sizeof(Block*));
                m_committed -= owner->bytes;
                m_capacity -= owner->end - owner->first;
                free(owner);
                continue;
            }
            cached += Capacity - MinObject;
        }
        SmallBlock* block = Small(owner);
        memset(block->holes, 0, sizeof(block->holes));
        // A densely packed Gen2 block cannot have gained objects while
        // remaining old-only. If every object was marked, its layout and
        // age map are unchanged. Only its trailing free range needs relinking.
        if (block->youngest == max_generation && block->denseCount &&
            block->markedCount == block->denseCount)
        {
            block->markedCount = 0;
            block->live = {};
            m_genBytes[max_generation] += block->denseBytes;
            m_collecting.promoted += block->denseBytes;
            AddHole(block, block->first + block->denseBytes, Capacity - block->denseBytes);
            link = &block->next;
            continue;
        }
        unsigned count = block->markedCount;
        block->markedCount = 0;
        // Coalescing adjacent holes invalidates object-start offsets.
        block->indexed = 0;
        Ages previous;
        // A nursery pass leaves every nonzero age intact. It only needs to
        // set age bits on the objects crossing from Gen0 to Gen1.
        bool preserve = m_condemned == 0;
        // Only a mixed block needs a snapshot. All other survivors have
        // the same age, so promote and account for them once per block.
        unsigned youngest = block->youngest;
        bool mixed = youngest != block->oldest;
        if (!preserve && mixed && count)
            previous = block->age;
        if (!preserve && block->oldest)
            block->age = {};
        block->oldest = 0;
        block->youngest = count ? max_generation : 0;
        uint8_t* cursor = block->first;
        size_t liveBytes = 0;
        unsigned uniformAge = m_deferPromotion ? 0 : min(youngest + 1, (unsigned)max_generation);
        bool dense = true;
        auto visit = [&](size_t index) {
            uint8_t* p = block->At(index);
            assert(p >= cursor && !header(p)->IsFree());
            if (pinned(p))
                clear_pinned(p);
            if (cursor != p)
            {
                dense = false;
                AddHole(block, cursor, p - cursor);
            }
            size_t bytes = ObjectSize(p);
            size_t offset = p - block->first;
            cursor = p + bytes;
            if (!mixed)
            {
                liveBytes += bytes;
                if (uniformAge)
                    block->age.Set(offset, uniformAge);
                return;
            }
            unsigned age = (preserve ? block->age : previous).Get(offset);
            if (age == 0 && m_deferPromotion)
                m_genBytes[0] += bytes;
            else if (age <= m_condemned)
            {
                age = min(age + 1, (unsigned)max_generation);
                m_genBytes[age] += bytes;
                m_collecting.promoted += bytes;
                block->age.Set(offset, age);
            }
            else if (!preserve)
                block->age.Set(offset, age);
            block->youngest = min((unsigned)block->youngest, age);
            block->oldest = max((unsigned)block->oldest, age);
        };
        if (count)
        {
            block->live.Drain(visit);
            if (!mixed)
            {
                block->youngest = block->oldest = (uint8_t)uniformAge;
                m_genBytes[uniformAge] += liveBytes;
                if (uniformAge)
                    m_collecting.promoted += liveBytes;
            }
        }
        assert(cursor <= block->end);
        block->denseCount = dense ? (uint16_t)count : 0;
        block->denseBytes = (uint16_t)(cursor - block->first);
        AddHole(block, cursor, block->end - cursor);
        link = &block->next;
    }
    m_sweepLink = nullptr;
#ifdef WASM_GC_BACKGROUND
    m_planCount = m_planIndex = 0;
#endif
    return true;
}

void WasmGCHeap::EndCollection(bool frame)
{
    m_live = 0;
    for (size_t bytes : m_genBytes)
        m_live += bytes;
    // Keep old-to-young edges remembered for the entire survival window.
    // A promoting pass leaves no Gen0 survivors. Reset through the last
    // published card when tracking stays active or starts again.
    m_deferred = m_deferPromotion ? m_deferred + 1 : 0;
    bool track = m_genBytes[max_generation] >= 256 * 1024;
    if (!frame && track && !m_deferPromotion)
        memset(m_cards, 0, ((size_t)m_high - 1) / CardSize + 1);
    m_lastLoad = uint64_t(__builtin_wasm_memory_size(0)) * BlockSize;
    if (!frame)
    {
        m_reusedOldBytes = 0;
        m_collectedAt = m_totalAllocated;
        m_unusable = 0;
    }
    if (m_condemned == max_generation)
    {
        m_lastFullAt = m_collectedAt;
        m_lastFullLive = m_live;
        // Amortize an expensive trace of a stable mature graph over more
        // nursery allocations. Live and committed growth and allocation
        // failure can still force an earlier full collection.
        constexpr uint64_t MiB = 1024 * 1024;
        m_fullInterval = min(4096 * MiB, max(256 * MiB, (uint64_t)m_live * 1024));
    }
    Snapshot& info = m_collecting;
    // Small survivor sets benefit from reusing a bounded set of hot blocks.
    // For sustained retention amortize tracing over a larger allocation run.
    size_t youngSurvivors = m_genBytes[0] + m_genBytes[1] - (m_condemned == 0 ? info.before[1] : 0);
    if (info.before[0] >= 128 * 1024 && youngSurvivors <= info.before[0] / 32)
        m_budget = 3 * 1024 * 1024;
    else
        m_budget = max((uint64_t)(5 * 1024 * 1024), (uint64_t)m_live);

    // Only mark scalar stores when the next automatic pass can be a
    // nursery collection. Explicit young collections scan all old objects
    // when the write barrier has been disabled. The barrier then marks
    // cards only for stores of references into blocks with Gen0 objects.
    m_trackWrites = track;
    if (!frame)
        ResetYoungRange();
    PublishYoungRange();
    uint64_t end = GetHighPrecisionTimeStamp();
    m_lastPause = end - m_lastStart;
    m_pauseTotal += m_lastPause;
    m_lastPause += m_framePause;
    m_framePause = 0;
    if (frame)
        m_lastStart = m_frameStart;
    info.index = m_count;
    info.generation = m_condemned;
    info.committed = m_committed;
    info.capacity = m_capacity;
    info.live = m_live;
    info.pins = m_pins;
    info.finalizers = m_finalize.GetPromotedCount();
    info.load = m_lastLoad;
    info.pause = m_lastPause;
    m_lastPromoted = info.promoted;
    uint64_t elapsed = end - m_started;
    info.pausePercent = elapsed ? (uint32_t)(m_pauseTotal * 10000 / elapsed) : 0;
    memcpy(info.after, m_genBytes, sizeof(m_genBytes));
    (m_condemned == max_generation ? m_full : m_young) = info;
}

[[noreturn]] static void HeapCorrupt(const char* message, void* address)
{
    char text[128];
    snprintf(text, sizeof(text), "Wasm GC heap verification failed: %s at %p", message, address);
    GCToEEInterface::LogErrorToHost(text);
    GCToEEInterface::HandleFatalError((unsigned int)COR_E_EXECUTIONENGINE);
    __builtin_unreachable();
}

// Checks one object of a heap block: its references inside the heap's
// address range point to the start of an object. Before a nursery-capable pass
// a reference from an older object to Gen0 must also have a dirty card.
void WasmGCHeap::VerifyObject(Block* block, uint8_t* p, bool checkCards)
{
    checkCards = checkCards && Age(block, p) > 0;
    go_through_object_cl(method_table(p), p, size(p), slot, {
        uint8_t* target = *slot;
        if (target)
        {
            Block* owner = Find(target);
            if (owner)
            {
                if (Locate(owner, target) != target || header(target)->IsFree())
                    HeapCorrupt("reference to a free or interior address", slot);
                if (checkCards && Age(owner, target) == 0 && !m_cards[(size_t)slot / CardSize])
                    HeapCorrupt("old-to-young reference without a dirty card", slot);
            }
            // Objects in the image need not be in a registered frozen
            // segment, but nothing between the blocks is an object.
            else if (target >= m_low && target < m_high && !IsInFrozenSegment((Object*)target))
                HeapCorrupt("reference to memory between heap blocks", slot);
        }
    });
}

void WasmGCHeap::VerifyHeap(bool afterCollection)
{
    // Locate builds and reads the object-start index only during a pass.
    bool inProgress = m_inProgress;
    m_inProgress = true;
    for (Block* block = m_blocks; block; block = block->next)
    {
        if (Find(block->first) != block || block->first >= block->end)
            HeapCorrupt("block missing from the directory", block);
        if (block->youngest > block->oldest)
            HeapCorrupt("block generations out of order", block);
        unsigned objects = 0;
        for (uint8_t* p = block->first; p < block->end; p += ObjectSize(p))
        {
            if (!method_table(p) || ObjectSize(p) < MinObject || p + ObjectSize(p) > block->end)
                HeapCorrupt("invalid object header or size", p);
            if (header(p)->IsFree())
                continue;
            ++objects;
            if (m_trackWrites && Age(block, p) == 0 && (block->first < m_youngLow || block->end > m_youngHigh))
                HeapCorrupt("Gen0 object outside the young range", p);
            if (block->dedicated ? p != block->first : (Age(block, p) < block->youngest || Age(block, p) > block->oldest))
                HeapCorrupt("object outside its block's generations", p);
            if (afterCollection && (block->dedicated ? block->marked : Small(block)->live.Test(block->Index(p))))
                HeapCorrupt("mark left after a collection", p);
            if (header(p)->ContainsGCPointers())
                VerifyObject(block, p, m_trackWrites);
        }
        if (!block->dedicated)
        {
            SmallBlock* small = Small(block);
            for (unsigned bin = 0; bin < BinCount; ++bin)
            {
                for (uint8_t* hole = small->holes[bin]; hole; hole = NextHole(hole))
                {
                    if (!block->Contains(hole) || !header(hole)->IsFree())
                        HeapCorrupt("free list entry is not a free object", hole);
                }
            }
        }
        else if (objects != 1)
            HeapCorrupt("dedicated block without its object", block);
    }
    m_inProgress = inProgress;
}
