// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "gcenv.h"
#include "gcenv.ee.h"

#include <sched.h>
#include <unistd.h>

#ifdef TARGET_BROWSER
#include <emscripten/heap.h>
#endif

#define WASM_PAGE_SIZE ((size_t)64 * 1024)

// The GC's memory. Linear memory has no address space that is reserved without being backed, so reserving memory
// allocates it, and linear memory cannot shrink, so released memory cannot be given back. The GC therefore takes its
// memory from the end of the linear memory with sbrk: neither wasi-libc's nor Emscripten's malloc gives memory back
// to sbrk, so what sbrk hands out has never been used, and the engine fills the memory that "memory.grow" adds with
// zeros. Reserving thus needs no clearing, also when other threads allocate at the same time. Released ranges are
// kept and reused by later reservations, which clear them first.
//
// Note: dlmalloc gives memory back to sbrk in one case, when it runs out of memory halfway through growing its heap.
// With threads, a reservation in between would then lose its end to the next sbrk; Emscripten's sbrk can move
// back, wasi-libc's cannot.

struct FreeRange
{
    uint8_t* Start;
    size_t Size;
    // Whether the range is still zero: what is left over from the alignment of a new reservation.
    bool IsZero;
};

// Releases are rare (segments the GC no longer needs) and adjacent ranges are merged, so a small table is enough.
// When it is full, the smallest range stays unused.
static const int MaxFreeRanges = 64;
static FreeRange s_freeRanges[MaxFreeRanges];
static int s_freeRangeCount;

#ifdef FEATURE_WASM_MANAGED_THREADS
static int s_freeRangesLock;

static void LockFreeRanges()
{
    while (__atomic_exchange_n(&s_freeRangesLock, 1, __ATOMIC_ACQUIRE) != 0)
    {
        sched_yield();
    }
}

static void UnlockFreeRanges()
{
    __atomic_store_n(&s_freeRangesLock, 0, __ATOMIC_RELEASE);
}
#else // !FEATURE_WASM_MANAGED_THREADS
static void LockFreeRanges()
{
}

static void UnlockFreeRanges()
{
}
#endif // !FEATURE_WASM_MANAGED_THREADS

// Adds a range to the table, merging it with the adjacent ones; a merged range is zero only if all its parts are.
// Called with the lock held.
static void AddFreeRange(uint8_t* start, size_t size, bool isZero)
{
    if (size == 0)
    {
        return;
    }

    int index = 0;
    while ((index < s_freeRangeCount) && (s_freeRanges[index].Start < start))
    {
        index++;
    }

    assert((index == 0) || (s_freeRanges[index - 1].Start + s_freeRanges[index - 1].Size <= start));
    assert((index == s_freeRangeCount) || (start + size <= s_freeRanges[index].Start));

    bool mergesWithPrevious = (index > 0) && (s_freeRanges[index - 1].Start + s_freeRanges[index - 1].Size == start);
    bool mergesWithNext = (index < s_freeRangeCount) && (start + size == s_freeRanges[index].Start);
    if (mergesWithPrevious && mergesWithNext)
    {
        s_freeRanges[index - 1].Size += size + s_freeRanges[index].Size;
        s_freeRanges[index - 1].IsZero = s_freeRanges[index - 1].IsZero && isZero && s_freeRanges[index].IsZero;
        memmove(&s_freeRanges[index], &s_freeRanges[index + 1], (s_freeRangeCount - index - 1) * sizeof(FreeRange));
        s_freeRangeCount--;
        return;
    }

    if (mergesWithPrevious)
    {
        s_freeRanges[index - 1].Size += size;
        s_freeRanges[index - 1].IsZero = s_freeRanges[index - 1].IsZero && isZero;
        return;
    }

    if (mergesWithNext)
    {
        s_freeRanges[index].Start = start;
        s_freeRanges[index].Size += size;
        s_freeRanges[index].IsZero = s_freeRanges[index].IsZero && isZero;
        return;
    }

    // A range smaller than a page cannot hold a reservation on its own.
    if (size < OS_PAGE_SIZE)
    {
        return;
    }

    if (s_freeRangeCount == MaxFreeRanges)
    {
        int smallest = 0;
        for (int i = 1; i < s_freeRangeCount; i++)
        {
            if (s_freeRanges[i].Size < s_freeRanges[smallest].Size)
            {
                smallest = i;
            }
        }

        if (s_freeRanges[smallest].Size >= size)
        {
            return;
        }

        memmove(&s_freeRanges[smallest], &s_freeRanges[smallest + 1], (s_freeRangeCount - smallest - 1) * sizeof(FreeRange));
        s_freeRangeCount--;
        if (smallest < index)
        {
            index--;
        }
    }

    memmove(&s_freeRanges[index + 1], &s_freeRanges[index], (s_freeRangeCount - index) * sizeof(FreeRange));
    s_freeRanges[index] = { start, size, isZero };
    s_freeRangeCount++;
}

// Takes an aligned range from the released ones. Called with the lock held.
static void* TakeFreeRange(size_t size, size_t alignment)
{
    for (int index = 0; index < s_freeRangeCount; index++)
    {
        FreeRange range = s_freeRanges[index];
        size_t startAddress = ALIGN_UP((size_t)range.Start, alignment);
        size_t headSize = startAddress - (size_t)range.Start;
        if ((startAddress < (size_t)range.Start) || (headSize > range.Size) || (size > range.Size - headSize))
        {
            continue;
        }

        uint8_t* start = (uint8_t*)startAddress;

        memmove(&s_freeRanges[index], &s_freeRanges[index + 1], (s_freeRangeCount - index - 1) * sizeof(FreeRange));
        s_freeRangeCount--;
        AddFreeRange(range.Start, start - range.Start, range.IsZero);
        AddFreeRange(start + size, range.Start + range.Size - (start + size), range.IsZero);

        if (!range.IsZero)
        {
            memset(start, 0, size);
        }
        return start;
    }

    return nullptr;
}

// Reserves memory: a released range if one fits, otherwise new memory from sbrk. The memory is zero.
static void* VirtualReserveInner(size_t size, size_t alignment, uint32_t flags)
{
    assert(!(flags & VirtualReserveFlags::WriteWatch) && "WriteWatch not supported on Wasm");
    if (alignment < OS_PAGE_SIZE)
    {
        alignment = OS_PAGE_SIZE;
    }

    LockFreeRanges();
    void* pRetVal = TakeFreeRange(size, alignment);
    UnlockFreeRanges();
    if (pRetVal != nullptr)
    {
        return pRetVal;
    }

    // What sbrk returns is aligned to its granule: wasi-libc's sbrk grows the memory by whole pages, Emscripten's
    // moves its break by multiples of the alignment of max_align_t.
#ifdef TARGET_WASI
    const size_t sbrkGranule = WASM_PAGE_SIZE;
#else // TARGET_BROWSER
    const size_t sbrkGranule = alignof(max_align_t);
#endif // TARGET_BROWSER
    // Grow from an aligned break, so that nothing is left over. If another thread moves the break in between, the
    // new memory may not be aligned; then reserve enough for any alignment.
    size_t currentBreak = (size_t)sbrk(0);
    size_t padding = ALIGN_UP(currentBreak, alignment) - currentBreak;
    for (int attempt = 0; attempt < 2; attempt++)
    {
        size_t request = ALIGN_UP(padding + size, sbrkGranule);
        if ((padding + size < size) || (request < padding + size) || (request > (size_t)INTPTR_MAX))
        {
            return nullptr;
        }

        uint8_t* base = (uint8_t*)sbrk((intptr_t)request);
        if (base == (uint8_t*)-1)
        {
            return nullptr;
        }

        size_t startAddress = ALIGN_UP((size_t)base, alignment);
        bool fits = (startAddress >= (size_t)base) && (startAddress - (size_t)base <= request - size);
        uint8_t* start = (uint8_t*)startAddress;

        LockFreeRanges();
        if (fits)
        {
            AddFreeRange(base, start - base, /* isZero */ true);
            AddFreeRange(start + size, base + request - (start + size), /* isZero */ true);
        }
        else
        {
            AddFreeRange(base, request, /* isZero */ true);
        }
        UnlockFreeRanges();

        if (fits)
        {
            return start;
        }

        padding = (alignment > sbrkGranule) ? (alignment - sbrkGranule) : 0;
    }

    return nullptr;
}

// Reserve virtual memory range.
// Parameters:
//  size      - size of the virtual memory range
//  alignment - requested memory alignment, 0 means no specific alignment requested
//  flags     - flags to control special settings like write watching
//  node      - the NUMA node to reserve memory on
// Return:
//  Starting virtual address of the reserved range
void* GCToOSInterface::VirtualReserve(size_t size, size_t alignment, uint32_t flags, uint16_t node)
{
    return VirtualReserveInner(size, alignment, flags);
}

// Release virtual memory range previously reserved using VirtualReserve
// Parameters:
//  address - starting virtual address
//  size    - size of the virtual memory range, which can be a part of a reserved range
// Return:
//  true if it has succeeded, false if it has failed
bool GCToOSInterface::VirtualRelease(void* address, size_t size)
{
    // Linear memory cannot shrink: keep the range for a later reservation.
    LockFreeRanges();
    AddFreeRange((uint8_t*)address, size, /* isZero */ false);
    UnlockFreeRanges();
    return true;
}

// Commit virtual memory range.
// Parameters:
//  size      - size of the virtual memory range
// Return:
//  Starting virtual address of the committed range
void* GCToOSInterface::VirtualReserveAndCommitLargePages(size_t size, uint16_t node)
{
    // Wasm has no concept of large pages
    void* pRetVal = VirtualReserveInner(size, OS_PAGE_SIZE, 0);
    if (VirtualCommit(pRetVal, size, node))
    {
        return pRetVal;
    }

    return nullptr;
}

// Commit virtual memory range. Reserved memory is already backed and zero, and decommitting zeroes it again.
// Parameters:
//  address - starting virtual address
//  size    - size of the virtual memory range
// Return:
//  true if it has succeeded, false if it has failed
bool GCToOSInterface::VirtualCommit(void* address, size_t size, uint16_t node)
{
    return TRUE;
}

// Decommit virtual memory range. The memory stays in use, but is zeroed: committing it again must give zeros.
// Parameters:
//  address - starting virtual address
//  size    - size of the virtual memory range
// Return:
//  true if it has succeeded, false if it has failed
bool GCToOSInterface::VirtualDecommit(void* address, size_t size)
{
    memset(address, 0, size);
    return TRUE;
}

// Reset virtual memory range. Indicates that data in the memory range specified by address and size is no
// longer of interest, but it should not be decommitted.
// Parameters:
//  address - starting virtual address
//  size    - size of the virtual memory range
//  unlock  - true if the memory range should also be unlocked
// Return:
//  true if it has succeeded, false if it has failed
bool GCToOSInterface::VirtualReset(void* address, size_t size, bool unlock)
{
    return false;
}

//
// CPU and memory limits.
//
void InitializeCGroup()
{
}

void CleanupCGroup()
{
}

uint64_t GetTotalPhysicalMemory_Wasm()
{
#ifdef TARGET_BROWSER
    // Note that Emscripten takes care not to return a value larger than max<size_t> here.
    return emscripten_get_heap_max();
#else // TARGET_WASI
    // WASI doesn't have any API that could return the maximum memory size. The build passes the value it gives the
    // linker ("--max-memory", from "WasiMaximumMemory") in this setting.
    static uint64_t s_maximumMemory;
    if (s_maximumMemory == 0)
    {
        int64_t maximumMemory;
        bool isSet = GCToEEInterface::GetIntConfigValue("GCWasmMaximumMemory", nullptr, &maximumMemory) && (maximumMemory > 0);
        s_maximumMemory = isSet ? (uint64_t)maximumMemory : 2 * 1024 * 1024 * 1024ULL; // 2GB, the default of "WasiMaximumMemory".
    }

    return s_maximumMemory;
#endif // TARGET_WASI
}

size_t GetRestrictedPhysicalMemoryLimit()
{
    // We must return a valid value here since you can't "overcommit" memory in WASM.
    return GetTotalPhysicalMemory_Wasm();
}

bool GetPhysicalMemoryUsed(size_t* val)
{
    *val = __builtin_wasm_memory_size(0) * WASM_PAGE_SIZE;
    if (*val == 0)
    {
        // This overflow can happen when all 4GB of memory are in use.
        *val = GetTotalPhysicalMemory_Wasm();
    }
    return true;
}
