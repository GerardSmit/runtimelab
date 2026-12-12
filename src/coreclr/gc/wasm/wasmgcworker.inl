// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Only the mutator enters the EE. The second instance imports the same
// memory with its own stack and runs two leaf operations on published data.
enum WorkerState : int
{
    Offline, Idle, MarkGraph, SweepBlocks, Working, Finished, Stopping, Failed
};

#ifndef WASM_GC_HELPER
// Keep the bridge usable before WASI _start and before reactor initialization.
// These seven words are the ABI shared with WasmGCWorker.mjs.
static struct
{
    int state;
    WasmGCHeap* heap;
    int marks;
    int sweeps;
    uint8_t* stackTop;
    int version;
    int enabled;
    alignas(16) uint8_t stack[32 * 1024];
} s_worker;

extern "C" void* WasmGCWorkerControl()
{
    s_worker.stackTop = s_worker.stack + sizeof(s_worker.stack);
    s_worker.version = 0x47430101;
    return &s_worker;
}

static bool WorkerAvailable()
{
    return __atomic_load_n(&s_worker.enabled, __ATOMIC_ACQUIRE) &&
           __atomic_load_n(&s_worker.state, __ATOMIC_ACQUIRE) == Idle;
}

static void PublishWorkerState(int state)
{
    __atomic_store_n(&s_worker.state, state, __ATOMIC_RELEASE);
    __builtin_wasm_memory_atomic_notify(&s_worker.state, 1);
}

void WasmGCHeap::Dispatch(unsigned job)
{
    s_worker.heap = this;
    m_job = job;
    PublishWorkerState(job);
}

bool WasmGCHeap::StartMark()
{
    // A nursery pass usually traces few objects after seeding the
    // remembered set. Avoid two worker round trips for that small tail.
    if (m_condemned != max_generation || m_live < 128 * 1024 || !WorkerAvailable())
        return false;

    // The mutator can grow the directory. Copy just its pointers and
    // reserve one lazy object-start bitmap per participating small block.
    size_t bytes = m_slots * sizeof(Block*);
    for (Block* b = m_blocks; b; b = b->next)
    {
        if (!b->dedicated)
        {
            b->workerStarts = nullptr;
            bytes += BitmapWords * sizeof(uint32_t);
        }
    }
    if (bytes > m_scratchBytes)
    {
        auto** storage = (Block**)realloc(m_snapshotDirectory, bytes);
        if (!storage)
            return false;
        m_snapshotDirectory = storage;
        m_scratchBytes = bytes;
    }
    m_snapshotSlots = m_slots;
    memcpy(m_snapshotDirectory, m_directory, m_slots * sizeof(Block*));
    m_workerCursor = (uint32_t*)(m_snapshotDirectory + m_slots);
    m_freeType = g_gc_pFreeObjectMethodTable;

    // Freeze the age maps and object layouts. New blocks can be allocated
    // while the worker owns the old blocks' mark bits and pending list.
    memcpy(m_sealed, m_free, sizeof(m_free));
    memset(m_free, 0, sizeof(m_free));
    m_bins = 0;
    m_dispatched = true;
    Dispatch(MarkGraph);
    return true;
}

bool WasmGCHeap::StartSweep()
{
    if (!m_dispatched || !WorkerAvailable())
        return false;
    if (!m_plans)
    {
        m_plans = (SweepPlan*)malloc(MaxPlans * sizeof(SweepPlan));
        if (!m_plans)
            return false;
    }
    m_planCount = m_planIndex = m_cached = 0;
    m_workerHead = m_blocks;
    m_freeType = g_gc_pFreeObjectMethodTable;
    m_sweepLink = &m_blocks;
    Dispatch(SweepBlocks);
    return true;
}

bool WasmGCHeap::JoinWorker(bool interrupt)
{
    if (!m_job)
        return true;
    int state = __atomic_load_n(&s_worker.state, __ATOMIC_ACQUIRE);
    if (!interrupt && state != Finished && state != Failed)
    {
        // A busy host may not have scheduled the helper yet. Once the
        // mutator spends half the extra allocation headroom, steal an
        // unclaimed job and resume the ordinary budgeted slices. Never
        // wait on a normal frame or steal a job already in progress.
        if (state != (int)m_job || m_totalAllocated - m_collectedAt + m_unusable < m_budget + m_budget / 4)
            return false;
    }

    // Explicit GC and allocation failure may steal an unclaimed job.
    // Once claimed the mutator must reacquire ownership before reusing
    // any block. Normal frame polls never wait for the worker.
    int expected = (int)m_job;
    if (!__atomic_compare_exchange_n(&s_worker.state, &expected, Idle, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
    {
        if (expected == Working)
        {
            if (!interrupt)
                return false;
            __builtin_wasm_memory_atomic_wait32(&s_worker.state, Working, INT64_C(5000000000));
            expected = __atomic_load_n(&s_worker.state, __ATOMIC_ACQUIRE);
        }
        // Never resume with a possibly live writer or a partial bitmap.
        if (expected != Finished)
        {
            GCToEEInterface::LogErrorToHost("Wasm GC worker failed to return heap ownership");
            GCToEEInterface::HandleFatalError((unsigned int)COR_E_EXECUTIONENGINE);
        }
        PublishWorkerState(__atomic_load_n(&s_worker.enabled, __ATOMIC_ACQUIRE) ? Idle : Offline);
    }
    if (m_job == MarkGraph)
    {
        for (unsigned bin = 0; bin < BinCount; ++bin)
        {
            if (SmallBlock* head = m_sealed[bin])
            {
                SmallBlock* last = head;
                while (last->nextFree[bin])
                    last = last->nextFree[bin];
                last->nextFree[bin] = m_free[bin];
                m_free[bin] = head;
                m_bins |= 1u << bin;
            }
        }
    }
    m_job = 0;
    return true;
}

bool WasmGCHeap::ApplyPlan(Block* owner)
{
    if (m_planIndex == m_planCount || m_plans[m_planIndex].owner != owner)
        return false;
    SweepPlan& plan = m_plans[m_planIndex++];
    SmallBlock* block = Small(owner);
    block->youngest = plan.youngest;
    block->oldest = plan.oldest;
    block->age = plan.age;
    block->live = {};
    block->markedCount = 0;
    block->indexed = 0;
    block->denseCount = plan.holes ? 0 : plan.count;
    block->denseBytes = plan.end;
    memset(block->holes, 0, sizeof(block->holes));
    for (unsigned i = 0; i < plan.holes; ++i)
        AddHole(block, block->first + plan.runs[i].offset, plan.runs[i].length);
    AddHole(block, block->first + plan.end, Capacity - plan.end);
    for (unsigned gen = 0; gen <= max_generation; ++gen)
        m_genBytes[gen] += plan.bytes[gen];
    m_collecting.promoted += plan.promoted;
    return true;
}
#else
// Reference slots can change while the mutator runs, including during
// bulk copies. Treat each word as a candidate, never a trusted pointer.
// The owner rescans dirty cards and roots before committing any marks.
void WasmGCHeap::TraceCandidate(uint8_t** slot, Work& next, Block* hint)
{
    uintptr_t value;
    if ((uintptr_t)slot % WordBytes == 0)
        value = __atomic_load_n((uintptr_t*)slot, __ATOMIC_RELAXED);
    else
    {
        // Wasm atomic word loads trap at unaligned addresses.
        value = 0;
        for (size_t i = 0; i < WordBytes; ++i)
            value |= (uintptr_t)__atomic_load_n((uint8_t*)slot + i, __ATOMIC_RELAXED) << (8 * i);
    }
    if (!value || value % WordBytes)
        return;

    uint8_t* p = (uint8_t*)value;
    Block* block = hint->Contains(p) ? hint : Find(p);
    if (!block)
        return;
    if (block->dedicated)
    {
        if (p != block->first)
            return;
    }
    else
    {
        size_t index = block->Index(p);
        if (Small(block)->live.Test(index))
            return;
        // Only walk immutable type and length fields of sealed objects.
        // A torn or stale value may retain garbage until the next cycle
        // but cannot make us trace from a hole or an interior address.
        if (!block->workerStarts)
        {
            uint32_t* starts = m_workerCursor;
            m_workerCursor += BitmapWords;
            memset(starts, 0, BitmapWords * sizeof(uint32_t));
            for (uint8_t* obj = block->first; obj < block->end; obj += ObjectSize(obj))
            {
                if (method_table(obj) != m_freeType)
                {
                    size_t i = block->Index(obj);
                    starts[i / 32] |= 1u << (i % 32);
                }
            }
            block->workerStarts = starts;
        }
        if (!(block->workerStarts[index / 32] & (1u << (index % 32))))
            return;
    }
    TraceInBlock(p, false, next, block);
}

// The worker reads object starts, immutable type/length fields and marks.
// It must never modify an object header or a list the mutator can walk.
bool WasmGCHeap::SweepPlan::Add(uint8_t* p, unsigned generation)
{
    size_t offset = p - owner->first;
    if (offset != end)
    {
        if (holes == sizeof(runs) / sizeof(runs[0]))
            return false;
        runs[holes++] = {end, (uint16_t)(offset - end)};
    }
    size_t length = ObjectSize(p);
    end = (uint16_t)(offset + length);
    ++count;
    generation = min(generation + 1, (unsigned)max_generation);
    promoted += length;
    youngest = min((unsigned)youngest, generation);
    oldest = max((unsigned)oldest, generation);
    age.Set(offset, generation);
    bytes[generation] += length;
    return true;
}

void WasmGCHeap::PlanSweep()
{
    for (Block* b = m_workerHead; b && m_planCount < MaxPlans; b = b->next)
    {
        if (b->dedicated || b->marked)
            continue;
        SmallBlock* block = Small(b);
        if (!block->markedCount || (b->youngest == max_generation && block->markedCount == block->denseCount))
            continue;
        SweepPlan& plan = m_plans[m_planCount];
        plan = {};
        plan.owner = block;
        plan.youngest = max_generation;
        bool fits = true;
        for (size_t i = 0; i < BitmapWords && fits; ++i)
        {
            for (uint32_t bits = block->live.bits[i]; bits; bits &= bits - 1)
            {
                uint8_t* p = b->At(i * 32 + __builtin_ctz(bits));
                if (!plan.Add(p, Age(b, p)))
                {
                    fits = false;
                    break;
                }
            }
        }
        // Overflows and empty blocks go through the ordinary owner sweep.
        if (fits && plan.count)
            ++m_planCount;
    }
}

void WasmGCHeap::ProcessWorkerJob(unsigned job)
{
    if (job == MarkGraph)
    {
        FrameBudget budget(1);
        MarkSlice(budget);
    }
    else
        PlanSweep();
}

extern "C" void WasmGCProcess(WasmGCHeap* heap, unsigned job)
{
    heap->ProcessWorkerJob(job);
}
#endif
