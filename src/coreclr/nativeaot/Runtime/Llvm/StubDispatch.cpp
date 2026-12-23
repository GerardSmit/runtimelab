// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include "daccess.h"
#include "Pal.h"
#include "rhbinder.h"
#include "MethodTable.h"
#include "ObjectLayout.h"
#include "volatile.h"
#include "thread.h"
#include "RestrictedCallouts.h"
#include "threadstore.h"
#include "threadstore.inl"
#include "thread.inl"
#include "ThreadLocal.h"

//
// Resolve the target without assuming its signature. WASM calls it at the use site.
// Native LLVM can generate a typed dispatch stub for a known cell and use this
// resolver on a cache miss. Generic virtual methods also use the resolver directly.
//

// Keep in sync with the managed "System.Runtime.DispatchCell".
struct DispatchCell
{
    MethodTable* m_pMethodTable; // The type of the object that "m_pCode" was resolved for (the monomorphic case).
    PCODE m_pCode;
};

// Looks up the dispatch cache and, on a miss, resolves the target and updates the cell / cache.
extern "C" PCODE F_CALL_CONV RhpResolveInterfaceMethod(void* pShadowStack, Object* pObject, DispatchCell* pCell);

// The cache of "System.Runtime.CachedInterfaceDispatch": a "GenericCache<Key, nint>" registered by
// "RhpRegisterDispatchCache". Probing it here, as the assembly stubs of the other platforms do, spares sites that
// see several types the cost of the managed resolver. Keep in sync with the managed "GenericCache.TryGet".
// The pointer-sized fields are naturally aligned, which matches the managed layout on 32-bit and 64-bit targets.
struct DispatchCacheEntry
{
    uint32_t m_version;
    DispatchCell* m_pCell;
    MethodTable* m_pMethodTable;
    PCODE m_pCode;
};

struct DispatchCacheTable
{
    MethodTable* m_pArrayType;
    uint32_t m_length;
    DispatchCacheEntry m_entries[1]; // The first entry only holds the hash shift in its first byte.
};

static_assert(sizeof(DispatchCacheEntry) == 4 * sizeof(void*), "Unexpected managed 'GenericCache.Entry' size");
static_assert(offsetof(DispatchCacheEntry, m_pCode) == 3 * sizeof(void*), "Unexpected managed 'GenericCache.Entry' layout");
static_assert(offsetof(DispatchCacheTable, m_length) == sizeof(void*), "Unexpected managed array layout");
static_assert(offsetof(DispatchCacheTable, m_entries) == 2 * sizeof(void*), "Unexpected managed array layout");

extern "C" DispatchCacheTable** g_pDispatchCache;

// The managed "Key.GetHashCode" and "GenericCache.HashToBucket", and the probe of the bucket. Returns null on a miss.
static FORCEINLINE PCODE LookUpDispatchCache(DispatchCacheTable* pTable, DispatchCell* pCell, MethodTable* pType)
{
    uintptr_t cell = (uintptr_t)pCell;
    uintptr_t context = (cell << 16) | (cell >> (sizeof(uintptr_t) * 8 - 16));
    uintptr_t key = context ^ (uintptr_t)pType;
#ifdef HOST_64BIT
    int32_t hash = (int32_t)key ^ (int32_t)(key >> 32);
    const uintptr_t HashMultiplier = 11400714819323198485ull;
#else
    int32_t hash = (int32_t)key;
    const uintptr_t HashMultiplier = 2654435769u;
#endif
    uint8_t hashShift = *(uint8_t*)&pTable->m_entries[0];
    uint32_t index = (uint32_t)(((uintptr_t)(intptr_t)hash * HashMultiplier) >> hashShift);
    uint32_t mask = pTable->m_length - 2;

    for (uint32_t i = 0; i < 8;)
    {
        DispatchCacheEntry* pEntry = &pTable->m_entries[index + 1];

        // The version is odd while the entry is being written. Zero marks the end of a probe sequence.
        uint32_t version = VolatileLoad(&pEntry->m_version);
        if ((version & 1) == 0)
        {
            if ((pEntry->m_pCell == pCell) && (pEntry->m_pMethodTable == pType))
            {
                PCODE pCode = VolatileLoad(&pEntry->m_pCode);
                if ((pEntry->m_version == version) && (pCode != NULL))
                {
                    return pCode;
                }
                break;
            }
        }

        if (version == 0)
        {
            break;
        }

        i++;
        index = (index + i) & mask;
    }

    return NULL;
}

//
// The managed resolver stores the first type that a cell sees, and never another one. A call site in shared code, such
// as the loop of a LINQ iterator, can see one type while the process starts and a different one from then on, and would
// probe the cache on every call. So sample the probes, and give the cells that keep missing the type they see most.
//
// A cell has two fields that dispatch sites read one after the other, so it can only change while no thread is between
// the two reads. No GC poll separates them, so that holds while all threads are stopped.
//
// The managed resolver ("UpdateDispatchCellCache") fills a new cell in two steps, the code first and then the type. A
// thread may be stopped between them, and writes its type later. So a cell without a type is not always one that was
// emptied here, and only those that were get a type here ("m_emptied").
//
// A probe does not tell how often the current type of the cell hits. So a cell that keeps missing is first emptied,
// which sends all of its calls here, and then gets the type that most of the next samples saw.
//

// One in this many probes is a sample. The count is per thread, as a shared one would move between the cores.
static const uint32_t DispatchSampleInterval = 64;
// The samples after a new combination of a cell and a type, and those after each collection. Sampling then stops, and
// sites that really see several types only pay for the test of "s_dispatchSamplesLeft".
static const int32_t DispatchSampleBudget = 4096;
static const int32_t DispatchSampleBudgetPerGC = 512;
// The samples between two stops of the threads that empty cells.
static const uint32_t DispatchStopInterval = 1024;
// The votes for one type that empty a cell. Doubles each time the cell changes, for sites that keep changing.
static const uint32_t DispatchVotesToEmpty = 64;
// The samples of an empty cell that decide its type.
static const uint32_t DispatchSamplesToDecide = 64;

struct DispatchSample
{
    DispatchCell* m_pCell;
    MethodTable* m_pMethodTable;
    uint32_t m_votes;
    uint32_t m_count;
    bool m_emptied; // The cell was emptied here and has no type yet. Only changes while all threads are stopped.
};

struct DispatchHistory
{
    DispatchCell* m_pCell;
    uint32_t m_changes;
};

static LLVM_RUNTIME_THREAD_LOCAL uint32_t t_dispatchProbeCount;
static volatile int32_t s_dispatchSamplesLeft;
static volatile uint32_t s_dispatchSamplesSinceStop;
static volatile int32_t s_dispatchCalloutRegistered;
static DispatchSample s_dispatchSamples[64];
static DispatchHistory s_dispatchHistory[256];

static uint32_t HashDispatchCell(DispatchCell* pCell)
{
    uintptr_t index = (uintptr_t)pCell / sizeof(DispatchCell);
    return (uint32_t)(index ^ (index >> 8));
}

// Call sites can settle on one type after sampling stopped, so sample a little after each collection.
static void ResumeDispatchSampling(uint32_t)
{
    if (s_dispatchSamplesLeft < DispatchSampleBudgetPerGC)
    {
        s_dispatchSamplesLeft = DispatchSampleBudgetPerGC;
    }
}

static bool ShouldChangeDispatchCell(const DispatchSample& sample)
{
    DispatchCell* pCell = sample.m_pCell;
    if (pCell == nullptr)
    {
        return false;
    }
    if (sample.m_emptied)
    {
        return sample.m_count >= DispatchSamplesToDecide;
    }
    if (VolatileLoadWithoutBarrier(&pCell->m_pMethodTable) == nullptr)
    {
        // The managed resolver is filling the cell.
        return false;
    }

    const DispatchHistory& history = s_dispatchHistory[HashDispatchCell(pCell) % ARRAY_SIZE(s_dispatchHistory)];
    uint32_t changes = (history.m_pCell == pCell) ? min(history.m_changes, 24u) : 0;
    return (sample.m_votes >= (DispatchVotesToEmpty << changes)) && (s_dispatchSamplesSinceStop >= DispatchStopInterval);
}

static NOINLINE void ChangeDispatchCells(void* pShadowStack)
{
    Thread* pThread = ThreadStore::GetCurrentThread();
    if (pThread->IsDoNotTriggerGcSet())
    {
        // A callout of the GC, which has stopped the threads itself.
        return;
    }

    // Taking the lock waits in preemptive mode, so a collection can run first, as it can in the managed resolver.
    pThread->SetDeferredTransitionFrame((PInvokeTransitionFrame*)pShadowStack);
    ThreadStore* pThreadStore = GetThreadStore();
    pThreadStore->LockThreadStore();
    pThreadStore->SuspendAllThreads(/* waitForGCEvent */ false);

    bool emptied = false;
    for (DispatchSample& sample : s_dispatchSamples)
    {
        if (!ShouldChangeDispatchCell(sample))
        {
            continue;
        }

        DispatchCell* pCell = sample.m_pCell;
        if (!sample.m_emptied)
        {
            pCell->m_pMethodTable = nullptr;
            sample.m_emptied = true;
            emptied = true;
        }
        // Threads write the fields of a sample without a lock, so the type may not belong to the cell. The lookup of
        // the pair settles that. If it fails, the next samples decide.
        else if (PCODE pCode = LookUpDispatchCache(*g_pDispatchCache, pCell, sample.m_pMethodTable))
        {
            pCell->m_pCode = pCode;
            pCell->m_pMethodTable = sample.m_pMethodTable;
            sample.m_emptied = false;

            DispatchHistory& history = s_dispatchHistory[HashDispatchCell(pCell) % ARRAY_SIZE(s_dispatchHistory)];
            history.m_changes = (history.m_pCell == pCell) ? history.m_changes + 1 : 1;
            history.m_pCell = pCell;
        }
        sample.m_votes = 0;
        sample.m_count = 0;
    }
    if (emptied)
    {
        s_dispatchSamplesSinceStop = 0;
    }
    s_dispatchSamplesLeft = DispatchSampleBudget;

    pThreadStore->ResumeAllThreads(/* waitForGCEvent */ false);
    pThreadStore->UnlockThreadStore();
}

// Returns "pCode", so that the caller can end with this call.
static NOINLINE PCODE F_CALL_CONV SampleDispatchProbe(void* pShadowStack, DispatchCell* pCell, MethodTable* pType, PCODE pCode)
{
    // Races between threads only lose samples.
    s_dispatchSamplesLeft = s_dispatchSamplesLeft - 1;
    s_dispatchSamplesSinceStop = s_dispatchSamplesSinceStop + 1;
    if ((s_dispatchCalloutRegistered == 0) && (PalInterlockedExchange(&s_dispatchCalloutRegistered, 1) == 0))
    {
        // Without memory for the registration, only new combinations resume sampling.
        RestrictedCallouts::RegisterGcCallout(GCRC_StartCollection, (void*)&ResumeDispatchSampling);
    }

    // A majority vote over the types of a cell, and over the cells that share the entry.
    DispatchSample& sample = s_dispatchSamples[HashDispatchCell(pCell) % ARRAY_SIZE(s_dispatchSamples)];
    if (sample.m_pCell != pCell)
    {
        if (sample.m_emptied)
        {
            // An empty cell keeps its entry until it has a type again.
            return pCode;
        }
        if (sample.m_votes > 0)
        {
            sample.m_votes--;
            return pCode;
        }
        sample.m_pCell = pCell;
        sample.m_count = 0;
    }

    sample.m_count++;
    if (sample.m_votes == 0)
    {
        sample.m_pMethodTable = pType;
    }
    if (sample.m_pMethodTable == pType)
    {
        sample.m_votes++;
    }
    else
    {
        sample.m_votes--;
    }

    if (ShouldChangeDispatchCell(sample))
    {
        ChangeDispatchCells(pShadowStack);
    }
    return pCode;
}

// Looks up the dispatch cache and calls the managed resolver on a miss. On native targets this is a separate function
// that "RhpResolveInterfaceDispatch" jumps to, so that the registers for the probe are not saved on the path where the
// cell matches the type of the object. It has the convention of the resolver, as the jump leaves the arguments in
// place. On WASM there are no registers to save, and a call costs more than an inlined probe.
#ifdef HOST_WASM
static FORCEINLINE
#else
static NOINLINE
#endif
PCODE F_CALL_CONV ProbeDispatchCache(void* pShadowStack, Object* pObject, DispatchCell* pCell)
{
    DispatchCacheTable** ppCache = g_pDispatchCache;
    if (ppCache == nullptr)
    {
        return RhpResolveInterfaceMethod(pShadowStack, pObject, pCell);
    }

    MethodTable* pType = pObject->GetMethodTable();
    PCODE pCode = LookUpDispatchCache(*ppCache, pCell, pType);
    if (pCode != NULL)
    {
        if ((s_dispatchSamplesLeft > 0) && ((++t_dispatchProbeCount % DispatchSampleInterval) == 0))
        {
            return SampleDispatchProbe(pShadowStack, pCell, pType, pCode);
        }
        return pCode;
    }

    // A new combination of a cell and a type.
    s_dispatchSamplesLeft = DispatchSampleBudget;
    return RhpResolveInterfaceMethod(pShadowStack, pObject, pCell);
}

FCIMPL2(PCODE, RhpResolveInterfaceDispatch, Object* pObject, DispatchCell* pCell)
{
    ASSERT(pObject != nullptr);

    // The managed side publishes the code before the type; reading the type first thus guarantees that the
    // code observed after a successful comparison is the one that belongs to it.
    MethodTable* pCachedType = VolatileLoad(&pCell->m_pMethodTable);
    if (pCachedType == pObject->GetMethodTable())
    {
        return pCell->m_pCode;
    }

    return ProbeDispatchCache(pShadowStack, pObject, pCell);
}
FCIMPLEND

// The helper used for resolving the targets of generic virtual methods (CORINFO_HELP_GVMLOOKUP_FOR_SLOT).
#ifdef _MSC_VER
// NAOT-LLVM: MSVC does not support symbol aliases; let the linker substitute the resolver instead.
#ifdef HOST_X86
#pragma comment(linker, "/alternatename:_RhpDispatchResolve=_RhpResolveInterfaceDispatch")
#else
#pragma comment(linker, "/alternatename:RhpDispatchResolve=RhpResolveInterfaceDispatch")
#endif
#elif defined(__APPLE__)
// NAOT-LLVM: Mach-O has no symbol aliases.
extern "C" PCODE RhpDispatchResolve(void* pShadowStack, Object* pObject, DispatchCell* pCell)
{
    return RhpResolveInterfaceDispatch(pShadowStack, pObject, pCell);
}
#else
extern "C" PCODE RhpDispatchResolve(void*, Object*, DispatchCell*) __attribute__((alias ("RhpResolveInterfaceDispatch")));
#endif
