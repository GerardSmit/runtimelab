// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The host may not advance its clock during a guest call. Bound work as
// well as time so even those hosts yield. Always allow one unit of progress.
struct WasmGCHeap::FrameBudget
{
#ifdef WASM_GC_HELPER
    uint64_t start = 0;
#else
    uint64_t start = GetHighPrecisionTimeStamp();
#endif
    uint64_t duration;
    uint64_t units = 0;
    unsigned poll = 0;

    // Reserve a little time for the last work unit and the EE transition.
    explicit FrameBudget(int microseconds) : duration(microseconds - microseconds / 10) {}

    bool More(unsigned cost)
    {
#ifdef WASM_GC_HELPER
        // The helper has no access to the host clock or runtime imports.
        return true;
#else
        if (units && (units >= duration * 64 ||
            (poll >= 128 && GetHighPrecisionTimeStamp() - start >= duration)))
            return false;
        units += cost;
        poll = (poll >= 128 ? 0 : poll) + cost;
        return true;
#endif
    }

    bool CanCommit() const
    {
        // Leave room for changed roots, new edges and weak handles.
        return !units || (units < duration * 32 && GetHighPrecisionTimeStamp() - start < duration / 2);
    }
};

void WasmGCHeap::RecordSlice(uint64_t start)
{
    uint64_t elapsed = GetHighPrecisionTimeStamp() - start;
    m_pauseTotal += elapsed;
    m_framePause += elapsed;
}

void WasmGCHeap::PromoteFrame(Object** slot, ScanContext*, uint32_t flags)
{
    Object* obj = *slot;
    if (flags & GC_CALL_INTERIOR)
        obj = s_wasmHeap->GetContainingObject(obj, true);
    // Record pins only at the final root scan. The application may drop
    // a pinned handle or interrupt this speculative mark between frames.
    s_wasmHeap->Trace((uint8_t*)obj, false, s_wasmHeap->m_next, nullptr);
}

// A mature scene can be the only root of a large young graph. Seed its
// remembered edges in bounded runs, before the final root scan.
bool WasmGCHeap::SeedNursery(FrameBudget& budget)
{
    while (m_remembered)
    {
        Block* block = m_remembered;
        if (!budget.More(4))
            return false;
        if (block->oldest && (!block->dedicated || header(block->first)->ContainsGCPointers()))
        {
            size_t first = (size_t)block->first / CardSize;
            size_t last = ((size_t)block->end - 1) / CardSize;
            m_card = max(first, m_card);
            while (m_card <= last)
            {
                if (!budget.More(16))
                    return false;
                size_t limit = min(last, m_card + 127);
                m_card = NextDirtyCard(m_cards, m_card, limit);
                if (m_card > limit)
                    continue;
                if (!budget.More(128))
                    return false;
                uint8_t* start = m_card == first ? block->first : (uint8_t*)(m_card * CardSize);
                limit = min(last, m_card + 3);
                while (m_card <= limit && m_cards[m_card])
                    ++m_card;
                ScanDirtyRun(block, start, m_card > last ? block->end : (uint8_t*)(m_card * CardSize));
            }
        }
        m_card = 0;
        m_remembered = block->next;
    }
    return true;
}

bool WasmGCHeap::MarkSlice(FrameBudget& budget)
{
    auto visit = [this](uint8_t** slot, Work& next) {
#ifdef WASM_GC_HELPER
        TraceCandidate(slot, next, m_next.owner);
#else
        Trace(*slot, false, next, m_next.owner);
#endif
    };
    while (m_next.object || m_pending)
    {
        if (!m_next.object)
        {
            Block* owner = m_pending;
            m_next = {owner->dedicated ? owner->first : owner->At(Small(owner)->live.Pop()), owner};
            if (owner->dedicated || !Small(owner)->live.groups)
                m_pending = owner->pendingNext;
        }

        uint8_t* p = m_next.object;
        size_t bytes = size(p);
        size_t chunk = min(bytes - m_offset, (size_t)4096);
        if (!budget.More(1 + chunk / 32))
            return false;
        if (bytes <= 4096)
        {
            // Like the synchronous marker, follow the first edge directly.
            Work next = {};
            go_through_object_nostart(method_table(p), p, bytes, slot, {
                visit(slot, next);
            });
            m_next = next;
            continue;
        }
        // Keep a large array in m_next across yields. Newly discovered
        // edges then go on the bitmap worklist, including self-block edges.
        uint8_t* start = p + m_offset;
        m_offset += chunk;
        uint8_t* end = p + m_offset;
        go_through_object(method_table(p), p, bytes, slot, start, true, end, {
            if ((uint8_t*)slot >= end)
                goto next_chunk;
            visit(slot, m_next);
        });
    next_chunk:
        if (m_offset == bytes)
        {
            m_next = {};
            m_offset = 0;
        }
    }
    return true;
}

void WasmGCHeap::RescanDedicated(Block* block, uint8_t* start, uint8_t* end)
{
    uint8_t* p = block->first;
    go_through_object(method_table(p), p, size(p), slot, start, true, end, {
        if ((uint8_t*)slot >= end)
            return;
        Mark((Object*)*slot, 0, block);
    });
}

void WasmGCHeap::RescanDirty()
{
    // Revisit stores even within a block and to old targets. Do not treat
    // dirty but unreachable objects as roots. Mark drains each newly found
    // graph synchronously before dependent handles and weak references run.
    for (Block* block = m_blocks; block; block = block->next)
    {
        if (block->dedicated ? !block->marked || !header(block->first)->ContainsGCPointers() : !Small(block)->markedCount)
            continue;
        size_t first = (size_t)block->first / CardSize;
        size_t last = ((size_t)block->end - 1) / CardSize;
        if (!block->dedicated)
        {
            if (NextDirtyCard(m_cards, first, last) > last)
                continue;
            // Sparse mixed blocks can contain thousands of dead objects.
            // Walk the marked starts only. Each Mark drains all pending
            // pairs before the next bitmap load.
            Bitmap& live = Small(block)->live;
            for (size_t i = 0; i < BitmapWords; ++i)
            {
                for (uint32_t bits = live.bits[i]; bits; bits &= bits - 1)
                {
                    uint8_t* p = block->At(i * 32 + __builtin_ctz(bits));
                    if (!header(p)->ContainsGCPointers())
                        continue;
                    size_t bytes = size(p);
                    size_t low = (size_t)p / CardSize;
                    size_t high = ((size_t)p + bytes - 1) / CardSize;
                    if (!m_cards[low] && (low == high || NextDirtyCard(m_cards, low + 1, high) > high))
                        continue;
                    go_through_object_nostart(method_table(p), p, bytes, slot, {
                        Mark((Object*)*slot, 0, block);
                    });
                }
            }
            continue;
        }
        size_t card = first;
        while ((card = NextDirtyCard(m_cards, card, last)) <= last)
        {
            uint8_t* start = card == first ? block->first : (uint8_t*)(card * CardSize);
            while (card <= last && m_cards[card])
                ++card;
            RescanDedicated(block, start, card > last ? block->end : (uint8_t*)(card * CardSize));
        }
    }
}

void WasmGCHeap::InterruptFrame()
{
#ifdef WASM_GC_BACKGROUND
    JoinWorker(true);
#endif
    if (m_marking)
    {
        uint64_t start = GetHighPrecisionTimeStamp();
        m_marking = false;
        m_remembered = nullptr;
        m_card = 0;
        m_pending = nullptr;
        m_next = {};
        m_offset = 0;
        for (Block* block = m_blocks; block; block = block->next)
        {
            if (block->dedicated)
                block->marked = false;
            else if (Small(block)->markedCount)
            {
                Small(block)->markedCount = 0;
                Small(block)->live = {};
            }
        }
        PublishYoungRange();
        RecordSlice(start);
        m_framePause = 0;
    }
    else if (m_sweepLink)
    {
        // Never start a new conservative scan while dead objects in the
        // unswept list could still contain references to reclaimed blocks.
        m_lastStart = GetHighPrecisionTimeStamp();
        Sweep(reason_alloc_soh);
        EndCollection(true);
    }
}

int WasmGCHeap::RequestFrame(int microseconds)
{
    if (microseconds <= 0 || m_noGc || m_inProgress || m_latency != pause_low_latency)
        return 0;
    // Leave headroom for allocations during marking. Hosts that stop
    // calling the hook still collect at the ordinary allocation limit.
    if (!m_marking && !m_sweepLink && Allocated() - m_collectedAt + m_unusable < m_budget * 7 / 8)
        return 0;

    // Reuse the NativeAOT collection entry to defer the P/Invoke transition
    // frame for the shadow-stack walk and dispatch finalizers on return.
    // GarbageCollect consumes the request before any callouts can reenter.
    int result = microseconds;
    m_frameRequest = &result;
    ::RhCollect(max_generation, 0, 0);
    return result;
}

int WasmGCHeap::Frame(int microseconds)
{
    FrameBudget budget(microseconds);
#ifdef WASM_GC_BACKGROUND
    if (!JoinWorker(false))
        return 1;
#endif
    Suspend();
    if (m_sweepLink)
    {
        m_lastStart = budget.start;
        if (Sweep(reason_alloc_soh, &budget))
        {
            EndCollection(true);
            if (GCConfig::GetHeapVerifyLevel() & GCConfig::HEAPVERIFY_GC)
                VerifyHeap(true);
        }
        else
            RecordSlice(budget.start);
        GCToEEInterface::RestartEE(true);
        return m_sweepLink ? 1 : 2;
    }

    if (!m_marking)
    {
#ifdef WASM_GC_BACKGROUND
        m_dispatched = false;
#endif
        m_frameStart = budget.start;
        m_condemned = UseNursery() ? 0 : max_generation;
        m_marking = true;
        m_remembered = m_condemned == 0 ? m_blocks : nullptr;
        // The scalar and bulk barriers set 0xff. Keep historical dirt as
        // 0x80 (visible to both card scanners) until the mark commits.
        // This also preserves the remembered set on cancellation.
        for (size_t i = (size_t)m_low / CardSize; i <= ((size_t)m_high - 1) / CardSize; ++i)
            m_cards[i] &= 0x80;
        PublishYoungRange();
        ScanContext sc;
        ScanStrongRoots(sc, PromoteFrame);
    }
    bool ready = SeedNursery(budget);
#ifdef WASM_GC_BACKGROUND
    if (ready && !m_dispatched && (m_next.object || m_pending) && StartMark())
        ready = false;
#endif
    if (!ready || !MarkSlice(budget) || !budget.CanCommit())
    {
        RecordSlice(budget.start);
        GCToEEInterface::RestartEE(true);
        return 1;
    }

    RecordSlice(budget.start);
    Collect(reason_alloc_soh, m_condemned, &budget);
    return m_sweepLink ? 1 : 2;
}

extern "C" int WasmGCFrame(int budgetMicroseconds)
{
    return s_wasmHeap ? s_wasmHeap->RequestFrame(budgetMicroseconds) : 0;
}
