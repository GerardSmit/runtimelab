// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The opt-in mark-and-sweep collector for single-threaded NativeAOT wasm32.
// It is built into libWasmGC.o and libWasmGCSimd.o, not into the runtime
// library. An app built with WasmGCMarkSweep=true links one of them, and its
// CreateGCHeap replaces the weak one of the runtime. Other apps do not
// contain any of this code.

#include "../gcinternal.h"

#if !defined(TARGET_WASM) || defined(FEATURE_WASM_MANAGED_THREADS) || defined(HOST_64BIT) || defined(SERVER_GC)
#error The Wasm mark-and-sweep collector supports single-threaded wasm32 only.
#endif

#include <stdio.h>
#include <string.h>
#ifdef __wasm_simd128__
#include <wasm_simd128.h>
#endif

extern "C" void RhCollect(uint32_t generation, uint32_t mode, int32_t lowMemory);

namespace WKS
{
#include "wasmgcslots.inl"

// Single-threaded NativeAOT wasm32. Non-moving generations with their own
// allocation contexts, side metadata and tracing worklist. Only the object
// format, EE interface, handle scans and finalization queue are shared with WKS.
class WasmGCHeap final : public IGCHeapInternal
{
    static constexpr size_t BlockSize = 64 * 1024;
    static constexpr size_t WordBytes = sizeof(uint32_t);
    // At least 3 KiB are occupied by the mark and age maps themselves.
    // Size the maps for the payload only and verify the bound below.
    static constexpr size_t MaxPayload = 61 * 1024;
    static constexpr size_t BitmapWords = MaxPayload / (32 * WordBytes);
    static constexpr size_t MinObject = free_object_base_size;
    static constexpr size_t MinHole = 512;
    static constexpr size_t BinCount = 14;
    // NativeAOT's wasm32 write barriers mark one byte per 1 KiB of heap.
    static constexpr size_t CardSize = 1024;
    static constexpr size_t MaxCardBytes = SIZE_MAX / CardSize + 1;
    static_assert(sizeof(void*) == WordBytes && MinObject == 12);
    static_assert(BlockSize < LARGE_OBJECT_SIZE);

    // One bit per possible object start. Empty and intact blocks skip the
    // bitmap walk, so marking only needs one word update per live object.
    struct Bitmap
    {
        // The extra zero word lets PendingStarts look across a word boundary.
        uint32_t bits[BitmapWords + 1];
        uint32_t words[(BitmapWords + 31) / 32];
        uint32_t groups;

        bool Test(size_t i) const { return (bits[i / 32] & (1u << (i % 32))) != 0; }

        bool Set(size_t i)
        {
            size_t word = i / 32;
            uint32_t mask = 1u << (i % 32);
            uint32_t old = bits[word];
            if (old & mask)
                return false;
            bits[word] = old | mask;
            return true;
        }

        template <class Visit>
        void Drain(Visit visit)
        {
            // Pending work is empty by sweep time. Walk pairs of mark
            // words with i64.ctz while keeping single-word updates in Set.
            static_assert(BitmapWords % 2 == 0);
            for (unsigned word = 0; word < BitmapWords; word += 2)
            {
                uint64_t b;
                memcpy(&b, bits + word, sizeof(b));
                if (!b)
                    continue;
                memset(bits + word, 0, sizeof(b));
                for (; b; b &= b - 1)
                    visit(word * 32 + __builtin_ctzll(b));
            }
        }

        // Objects start at least three words apart. A pair of adjacent
        // bits therefore names a live object still waiting to be scanned.
        // Keep summaries by start word, even if the pair straddles words.
        uint32_t PendingStarts(size_t word) const
        {
            uint32_t b = bits[word];
            return b & ((b >> 1) | (bits[word + 1] << 31));
        }

        void Push(size_t i)
        {
            size_t word = i / 32;
            size_t group = word / 32;
            assert(Test(i) && !Test(i + 1));
            bits[(i + 1) / 32] |= 1u << ((i + 1) % 32);
            words[group] |= 1u << (word % 32);
            groups |= 1u << group;
        }

        size_t Pop()
        {
            unsigned group = __builtin_ctz(groups);
            unsigned word = group * 32 + __builtin_ctz(words[group]);
            uint32_t pending = PendingStarts(word);
            assert(pending);
            size_t i = word * 32 + __builtin_ctz(pending);
            bits[(i + 1) / 32] &= ~(1u << ((i + 1) % 32));
            if ((pending & (pending - 1)) == 0)
            {
                if ((words[group] &= words[group] - 1) == 0)
                    groups &= groups - 1;
            }
            return i;
        }
    };

    // Two distinct object starts cannot occur in the same minimum-object
    // interval. Store four ages per byte, including across unaligned gaps.
    struct Ages
    {
        uint8_t ages[(MaxPayload + 4 * MinObject - 1) / (4 * MinObject)];

        unsigned Get(size_t offset) const
        {
            size_t i = offset / MinObject;
            return (ages[i / 4] >> (2 * (i % 4))) & 3;
        }

        void Set(size_t offset, unsigned age)
        {
            size_t i = offset / MinObject;
            ages[i / 4] |= age << (2 * (i % 4));
        }
    };

    struct Block
    {
        Block* next;
        Block* pendingNext;
        size_t bytes;
        uint8_t* first;
        uint8_t* end;
        bool dedicated;
        uint8_t youngest;
        uint8_t oldest;
        bool marked;
#ifdef WASM_GC_BACKGROUND
        // Published only while the worker owns the mark worklist.
        uint32_t* workerStarts;
#endif

        bool Contains(uint8_t* p) const { return p >= first && p < end; }
        size_t Index(uint8_t* p) const { return (p - first) / WordBytes; }
        uint8_t* At(size_t i) const { return first + i * WordBytes; }
    };

    // Dedicated allocations contain one object. Keep their mark and age
    // in the common header and omit all per-object and per-card metadata.
    struct SmallBlock : Block
    {
        uint8_t indexed;
        uint16_t markedCount;
        uint16_t denseCount;
        uint16_t denseBytes;
        uint16_t starts[MaxPayload / CardSize];
        // A nursery pass can unlink all holes of a participating block at
        // once, leaving the free lists in untouched old blocks intact.
        uint8_t* holes[BinCount];
        SmallBlock* nextFree[BinCount];
        Ages age;
        Bitmap live;
    };

    static SmallBlock* Small(Block* block)
    {
        assert(!block->dedicated);
        return static_cast<SmallBlock*>(block);
    }

    static unsigned Age(Block* block, uint8_t* p)
    {
        return block->youngest == block->oldest ? block->youngest : Small(block)->age.Get(p - block->first);
    }

    // Leave space for the sync word even when a biased allocation starts
    // four bytes earlier to align its first field.
    static constexpr size_t SingleOffset = (sizeof(Block) + plug_skew + WordBytes + 7) & ~size_t(7);
    static constexpr size_t DataOffset = (sizeof(SmallBlock) + plug_skew + WordBytes + 7) & ~size_t(7);
    static constexpr size_t Capacity = BlockSize - DataOffset;
    static_assert(Capacity <= MaxPayload);

    // No object bigger than half a block can share it with another of the
    // same size. Give those objects an exact-sized allocation instead. Each
    // block covers at least one directory stride. Grow a flat directory
    // with the heap so the marker needs only one indexed load per probe.
    static constexpr size_t Stride = BlockSize / 2;
    static constexpr size_t MaxSlots = SIZE_MAX / Stride + 1;
    Block** m_directory = nullptr;
    size_t m_slots = 0;
    Block* m_blocks = nullptr;
    Block* m_pending = nullptr;

    struct Work
    {
        uint8_t* object;
        Block* owner;
    };

    uint8_t* m_low = nullptr;
    uint8_t* m_high = nullptr;
    uint8_t* m_cards = nullptr;
    size_t m_cardBytes = 0;
    bool m_trackWrites = false;
    bool m_deferPromotion = false;
    unsigned m_deferred = 0;
    uint8_t* m_contextEnd = nullptr;

    // Keep a valid free-object header on every hole. Even a minimum-size
    // free object has a sync word for the link, cleared before allocation.
    SmallBlock* m_free[BinCount] = {};
    uint32_t m_bins = 0;
    static unsigned Bias(uint8_t* p) { return ((size_t)p / WordBytes) & 1; }
    // Bins start at 8..15 bytes and end at 32..63 KiB plus empty blocks.
    static unsigned Bin(size_t bytes) { return 31u - __builtin_clz(bytes) - 3; }
    static uint8_t*& NextHole(uint8_t* start) { return free_list_undo(start); }
    static size_t ObjectSize(uint8_t* p) { return Align(size(p)); }

    struct Frozen
    {
        Frozen* next;
        uint8_t* first;
        uint8_t* end;
    };
    Frozen* m_frozen = nullptr;
    CFinalize m_finalize;
    bool m_inProgress = false;
    unsigned m_count = 0;
    unsigned m_condemned = max_generation;
    unsigned m_counts[max_generation + 1] = {};
    uint64_t m_lastFullAt = 0;
    uint64_t m_fullInterval = 0;
    size_t m_lastFullLive = 0;
    size_t m_genBytes[max_generation + 1] = {};
    size_t m_newOldBytes = 0;
    // Capacity of previously old blocks opened for nursery allocations
    // since the last collection. A young pass has to walk these blocks.
    size_t m_reusedOldBytes = 0;
    uint64_t m_totalAllocated = 0;
    uint64_t m_collectedAt = 0;
    uint64_t m_budget = 2 * 1024 * 1024;
    size_t m_unusable = 0;
    size_t m_committed = 0;
    size_t m_live = 0;
    size_t m_pins = 0;
    uint64_t m_started = 0;
    uint64_t m_lastStart = 0;
    uint64_t m_lastPause = 0;
    uint64_t m_pauseTotal = 0;
    uint64_t m_available = 0;
    uint64_t m_lastLoad = 0;
    size_t m_capacity = 0;
    struct Snapshot
    {
        unsigned index;
        unsigned generation;
        size_t committed;
        size_t capacity;
        size_t live;
        size_t pins;
        size_t finalizers;
        size_t promoted;
        uint64_t load;
        uint64_t pause;
        uint32_t pausePercent;
        size_t before[max_generation + 1];
        size_t after[max_generation + 1];
        size_t beforeFree;
    };
    Snapshot m_full = {};
    Snapshot m_young = {};
    // Keep the last published statistics intact until the last sweep slice.
    Snapshot m_collecting = {};
    Snapshot& Current() { return m_full.index > m_young.index ? m_full : m_young; }
    int m_latency = pause_batch;
    int m_lohCompactionMode = loh_compaction_default;
    size_t m_lastPromoted = 0;
    // Small and dedicated allocations are counted apart for no-GC regions.
    uint64_t m_uohAllocated = 0;

    // A no-GC region ends when either budget is exceeded. Its blocks for
    // small objects exist before it starts. Large objects get a malloc
    // reserve that is released right before each of their allocations.
    bool m_noGc = false;
    uint64_t m_noGcStart = 0;
    uint64_t m_noGcBudget = 0;
    uint64_t m_noGcSohEnd = 0;
    uint64_t m_noGcLohEnd = 0;
    void* m_noGcReserve = nullptr;
    size_t m_noGcReserveBytes = 0;
    int m_noGcStatus = end_no_gc_not_in_progress;
    NoGCRegionCallbackFinalizerWorkItem* m_noGcCallback = nullptr;
    uint64_t m_noGcCallbackAt = 0;
    FinalizerWorkItem* m_extraWork = nullptr;

    // Full GC notification. With one thread a wait cannot block, so it
    // reports whether the next full collection is near or has happened.
    bool m_fullGcNotify = false;
    bool m_fullGcCancelled = false;
    uint32_t m_fullGcPercent = 0;
    unsigned m_fullGcSeen = 0;

    // Gen0 objects only live in blocks inside this range. The write
    // barrier marks a card only for stores of references into it.
    uint8_t* m_youngLow = MAX_PTR;
    uint8_t* m_youngHigh = MAX_PTR;

    // A speculative mark can be discarded. After weak handles are processed
    // the collection is committed and an interruption must finish the sweep.
    struct FrameBudget;
    int* m_frameRequest = nullptr;
    bool m_marking = false;
    Block* m_remembered = nullptr;
    size_t m_card = 0;
    Work m_next = {};
    size_t m_offset = 0;
    Block** m_sweepLink = nullptr;
    size_t m_cached = 0;
    uint64_t m_frameStart = 0;
    uint64_t m_framePause = 0;

#ifdef WASM_GC_BACKGROUND
#include "wasmgcworker.h"
#endif

    static void PromoteFrame(Object** slot, ScanContext* sc, uint32_t flags);
    int Frame(int microseconds);
    bool SeedNursery(FrameBudget& budget);
    bool MarkSlice(FrameBudget& budget);
    void RescanDirty();
    void RescanDedicated(Block* block, uint8_t* start, uint8_t* end);
    void InterruptFrame();
    void RecordSlice(uint64_t start);
    void Suspend();
    void ScanStrongRoots(ScanContext& sc, promote_func* promote);
    bool UseNursery() const;

    uint64_t Allocated() const;
    uint64_t SmallAllocated() const { return Allocated() - m_uohAllocated; }
    void RetireContext(gc_alloc_context* ac, bool unused);
    void AddYoungBlock(Block* block);
    void ResetYoungRange();
    void PublishYoungRange();
    bool ExceedsNoGCBudget(bool dedicated, size_t bytes) const;
    void ReleaseNoGCReserve();
    void LeaveNoGCRegion(int status);
    void ScheduleNoGCCallback(bool abandoned);
    void CheckNoGCCallback();
    bool ScanForFinalization(unsigned generation);
    void VerifyHeap(bool afterCollection);
    void VerifyObject(Block* block, uint8_t* p, bool checkCards);
    Object* FinishAllocation(uint8_t* object, size_t bytes, uint32_t flags);
    Block* Find(uint8_t* p) const;
    Block* NewBlock(size_t bytes, bool bias);
    void PublishBounds(Block* block);
    void AddHole(SmallBlock* block, uint8_t* start, size_t length);
    void UnlinkHole(SmallBlock** owner, uint8_t** link, unsigned bin);
    Work TakeHole(size_t bytes, bool align8, bool bias, unsigned maxProbes = 8);
    bool ExpandContext(gc_alloc_context* ac, size_t needed);
    void StartContext(gc_alloc_context* ac, Work hole, size_t needed);
    bool PreferFullCollection() const;
    void TraceInBlock(uint8_t* p, bool pin, Work& next, Block* block, bool wholeSmallBlock = false);
    void Trace(uint8_t* p, bool pin, Work& next, Block* hint);
    Work TraceSeries(uint8_t* p, size_t bytes);
    void Mark(Object* object, uint32_t flags, Block* hint = nullptr);
    static void Promote(Object** slot, ScanContext* sc, uint32_t flags);
    void Collect(gc_reason reason, unsigned generation = max_generation, FrameBudget* budget = nullptr);
    void BeginCollection(bool frame);
    void ScanOlderBlocks(bool frame);
    void ScanDirtyRun(Block* block, uint8_t* start, uint8_t* end);
    uint8_t* Locate(Block* block, uint8_t* candidate);
    bool Sweep(gc_reason reason, FrameBudget* budget = nullptr);
    void EndCollection(bool frame = false);
    uint8_t* WalkNext(uint8_t* p);

public:
#ifdef WASM_GC_BACKGROUND
    void ProcessWorkerJob(unsigned job);
#endif
    int RequestFrame(int microseconds);
    HRESULT Initialize() override;
    void Shutdown() override;
    Object* Alloc(gc_alloc_context* ac, size_t bytes, uint32_t flags) override;
    void FixAllocContext(gc_alloc_context* ac, void*, void*) override;
    void PublishObject(uint8_t*) override {}
    HRESULT GarbageCollect(int generation, bool, int) override
    {
        if (m_frameRequest)
        {
            int* request = m_frameRequest;
            m_frameRequest = nullptr;
            *request = Frame(*request);
            return S_OK;
        }
        Collect(reason_induced, min((unsigned)generation, (unsigned)max_generation));
        return S_OK;
    }
    Object* GetContainingObject(void* ptr, bool) override;
    bool IsHeapPointer(void* ptr, bool small) override;
    bool IsPromoted(Object* obj) override;
    bool IsPromoted2(Object* obj, bool) override { return IsPromoted(obj); }
    bool IsLargeObject(Object* obj) override { return ObjectSize((uint8_t*)obj) >= LARGE_OBJECT_SIZE; }
    bool IsEphemeral(Object* obj) override { return WhichGeneration(obj) < max_generation; }
    unsigned WhichGeneration(Object* obj) override
    {
        auto* p = (uint8_t*)obj;
        Block* block = Find(p);
        if (!block)
            return INT32_MAX;
        unsigned age = Age(block, p);
        // The atomic remark aged the handle and finalization queues.
        // Only unswept survivors still carry their mark.
        if (m_sweepLink && age <= m_condemned &&
            (block->dedicated ? block->marked : Small(block)->live.Test(block->Index(p))))
            return min(age + 1, (unsigned)max_generation);
        return age;
    }
    unsigned GetCondemnedGeneration() override { return m_condemned; }
    unsigned GetGcCount() override { return m_count; }
    int CollectionCount(int generation, int) override { return (unsigned)generation <= max_generation ? m_counts[generation] : 0; }
    size_t GetPromotedBytes(int) override { return m_lastPromoted; }
    uint64_t GetTotalAllocatedBytes() override { return m_totalAllocated; }
    size_t GetTotalBytesInUse() override;
    size_t GetCurrentObjSize() override { return GetTotalBytesInUse(); }
    size_t GetValidSegmentSize(bool) override { return BlockSize; }
    bool IsValidSegmentSize(size_t bytes) override { return bytes >= BlockSize && bytes % BlockSize == 0; }
    size_t GetLOHThreshold() override { return LARGE_OBJECT_SIZE; }
    uint64_t GetGenerationBudget(int generation) override
    {
        // Gen0 and Gen1 share the nursery budget. Older generations are
        // collected after the allocation interval between full passes.
        return generation < max_generation ? m_budget : m_fullInterval;
    }
    int GetNumberOfHeaps() override { return 1; }
    int GetHomeHeapNumber() override { return 0; }
    bool IsThreadUsingAllocationContextHeap(gc_alloc_context*, int thread) override { return thread == 0; }
    void SetGCInProgress(bool value) override { m_inProgress = value; }
    bool IsGCInProgressHelper(bool) override { return m_inProgress; }
    bool RuntimeStructuresValid() override { return GCScan::GetGcRuntimeStructuresValid(); }
    bool StressHeap(gc_alloc_context*) override
    {
        // Alternate nursery and full passes so stress covers the cards too.
        Collect(reason_gcstress, (m_count & 1) ? max_generation : 0);
        return true;
    }
    bool RegisterForFinalization(int, Object* obj) override;
    void SetFinalizationRun(Object* obj) override { obj->GetHeader()->SetBit(BIT_SBLK_FINALIZER_RUN); }
    Object* GetNextFinalizable() override { return m_finalize.GetNextFinalizableObject(); }
    size_t GetNumberOfFinalizable() override { return m_finalize.GetNumberFinalizableObjects(); }
    FinalizerWorkItem* GetExtraWorkForFinalization() override
    {
        FinalizerWorkItem* work = m_extraWork;
        m_extraWork = nullptr;
        return work;
    }
    segment_handle RegisterFrozenSegment(segment_info* info) override;
    void UnregisterFrozenSegment(segment_handle handle) override;
    void UpdateFrozenSegment(segment_handle handle, uint8_t* end, uint8_t*) override;
    bool IsInFrozenSegment(Object* obj) override;

    // No background collection, thread coordination or asynchronous notifications.
    bool IsConcurrentGCInProgress() override { return false; }
    bool IsConcurrentGCEnabled() override { return false; }
    void TemporaryEnableConcurrentGC() override {}
    void TemporaryDisableConcurrentGC() override {}
    void WaitUntilConcurrentGCComplete() override {}
    HRESULT WaitUntilConcurrentGCCompleteAsync(int) override { return S_OK; }
    uint32_t WaitUntilGCComplete(bool) override { return 0; }
    void SetWaitForGCEvent() override {}
    void ResetWaitForGCEvent() override {}
    void SetSuspensionPending(bool) override {}
    void SetYieldProcessorScalingFactor(float) override {}
    bool RegisterForFullGCNotification(uint32_t gen2Percentage, uint32_t) override;
    bool CancelFullGCNotification() override;
    int WaitForFullGCApproach(int) override;
    int WaitForFullGCComplete(int) override;
    int GetGcLatencyMode() override { return m_noGc ? pause_no_gc : m_latency; }
    int SetGcLatencyMode(int mode) override
    {
        if (m_noGc)
            return set_pause_mode_no_gc;
        // Match workstation GC without background collections.
        if (mode != pause_sustained_low_latency && mode != m_latency)
        {
            InterruptFrame();
            m_latency = mode;
        }
        return set_pause_mode_success;
    }
    // Objects never move, so the mode only changes what is reported.
    int GetLOHCompactionMode() override { return m_lohCompactionMode; }
    void SetLOHCompactionMode(int mode) override { m_lohCompactionMode = mode; }
    int RefreshMemoryLimit() override;
    void SetReservedVMLimit(size_t) override {}
    int StartNoGCRegion(uint64_t total, bool lohSizeKnown, uint64_t lohSize, bool disallowGC) override;
    int EndNoGCRegion() override;
    enable_no_gc_region_callback_status EnableNoGCRegionCallback(NoGCRegionCallbackFinalizerWorkItem* callback,
                                                                 uint64_t totalSize) override;

    size_t GetNow() override { return (size_t)(GetHighPrecisionTimeStamp() / 1000); }
    size_t GetLastGCStartTime(int) override { return (size_t)(m_lastStart / 1000); }
    size_t GetLastGCDuration(int) override { return (size_t)(m_lastPause / 1000); }
    int64_t GetTotalPauseDuration() override { return m_pauseTotal * 10; }
    int GetLastGCPercentTimeInGC() override;
    size_t GetLastGCGenerationSize(int gen) override { return (unsigned)gen <= max_generation ? Current().after[gen] : 0; }
    uint32_t GetMemoryLoad() override;
    void GetMemoryInfo(uint64_t*, uint64_t*, uint64_t*, uint64_t*, uint64_t*, uint64_t*, uint64_t*,
                       uint64_t*, uint64_t*, uint64_t*, uint32_t*, uint32_t*, bool*, bool*, uint64_t*, uint64_t*, int) override;
    void EnumerateConfigurationValues(void* context, ConfigurationValueFunc fn) override
    {
        GCConfig::EnumerateConfigurationValues(context, fn);
        fn(context, "WasmMarkSweep", "System.GC.WasmMarkSweep", GCConfigurationType::Boolean, 1);
    }

    Object* NextObj(Object* object) override;
    void ValidateObjectMember(Object* obj) override { assert(IsHeapPointer(obj, false) || IsInFrozenSegment(obj)); }
    unsigned GetGenerationWithRange(Object* obj, uint8_t** begin, uint8_t** end, uint8_t** reserved) override;
    void DiagWalkObject(Object* obj, walk_fn fn, void* context) override;
    void DiagWalkObject2(Object* obj, walk_fn2 fn, void* context) override;
    void DiagWalkHeap(walk_fn fn, void* context, int, bool large) override;
    void DiagWalkHeapWithACHandling(walk_fn fn, void* context, int gen, bool large) override
    {
        DiagWalkHeap(fn, context, gen, large);
    }
    void DiagWalkSurvivorsWithType(void*, record_surv_fn, void*, walk_surv_type, int) override {}
    void DiagWalkFinalizeQueue(void*, fq_walk_fn fn) override { m_finalize.WalkFReachableObjects(fn); }
    void DiagScanFinalizeQueue(fq_scan_fn fn, ScanContext* sc) override { m_finalize.GcScanRoots(fn, 0, sc); }
    void DiagScanHandles(handle_scan_fn fn, int, ScanContext* sc) override
    {
        GCScan::GcScanHandlesForProfilerAndETW(max_generation, sc, fn);
    }
    void DiagScanDependentHandles(handle_scan_fn fn, int, ScanContext* sc) override
    {
        GCScan::GcScanDependentHandlesForProfilerAndETW(max_generation, sc, fn);
    }
    void DiagDescrGenerations(gen_walk_fn fn, void* context) override;
    void DiagTraceGCSegments() override {}
    void DiagGetGCSettings(EtwGCSettingsInfo* info) override { *info = {}; }
    void ControlEvents(GCEventKeyword, GCEventLevel) override {}
    void ControlPrivateEvents(GCEventKeyword, GCEventLevel) override {}
    void NullBridgeObjectsWeakRefs(size_t, void*) override {}
};

// Explicit heap limits and tuning settings must retain their workstation
// semantics. Heap verification and GC stress work with both heaps.
// Selection cannot change after initialization.
static bool UseWasmMarkSweep()
{
    bool enabled = false;
    GCToEEInterface::GetBooleanConfigValue("GCWasmMarkSweep", "System.GC.WasmMarkSweep", &enabled);
    if (!enabled)
        return false;

    int64_t latency = GCConfig::GetLatencyMode(pause_batch);
    // Single-threaded Wasm has no server GC, so its setting is ignored like
    // on the workstation heap. The Blazor SDK sets it by default.
    return !GCConfig::GetGCProvModeStress() && !GCConfig::GetForceCompact() && !GCConfig::GetRetainVM() &&
           GCConfig::GetGCHeapHardLimit() == 0 && GCConfig::GetGCHeapHardLimitPercent() == 0 &&
           GCConfig::GetGCHeapHardLimitSOH() == 0 && GCConfig::GetGCHeapHardLimitSOHPercent() == 0 &&
           GCConfig::GetGCHeapHardLimitLOH() == 0 && GCConfig::GetGCHeapHardLimitLOHPercent() == 0 &&
           GCConfig::GetGCHeapHardLimitPOH() == 0 && GCConfig::GetGCHeapHardLimitPOHPercent() == 0 &&
           GCConfig::GetSegmentSize() == 0 && GCConfig::GetGen0Size() == 0 &&
           GCConfig::GetGCGen0MaxBudget() == 0 && GCConfig::GetGCGen1MaxBudget() == 0 &&
           GCConfig::GetGCDGen0GrowthPercent() == 0 && GCConfig::GetGCDGen0GrowthMinFactor() == 0 &&
           GCConfig::GetGCDGen0GrowthMaxFactor() == 0 && GCConfig::GetGCDTargetTCP() == 0 &&
           GCConfig::GetGCRegionSize() == 0 && GCConfig::GetGCRegionRange() == 0 &&
           GCConfig::GetLOHThreshold() == LARGE_OBJECT_SIZE && GCConfig::GetLOHCompactionMode() == 0 &&
           latency >= pause_batch && latency <= pause_low_latency && GCConfig::GetLatencyLevel() == 1 &&
           GCConfig::GetCompactRatio() == 0 && GCConfig::GetGCConserveMem() == 0 &&
           GCConfig::GetGCHighMemPercent() == 0 && GCConfig::GetGCTotalPhysicalMemory() == 0;
}

// Replaces the weak definition in gcee.cpp. The workstation heap stays the
// default unless the app selects this one.
static WasmGCHeap* s_wasmHeap;

IGCHeapInternal* CreateGCHeap()
{
    if (UseWasmMarkSweep())
        return s_wasmHeap = new (nothrow) WasmGCHeap();
    return new (nothrow) GCHeap();
}

#include "wasmgcframe.inl"
#ifdef WASM_GC_BACKGROUND
#include "wasmgcworker.inl"
#endif
#include "wasmgcscan.inl"

#include "wasmgcalloc.inl"
#include "wasmgcapi.inl"
} // namespace WKS
