// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TODO-LLVM: serves the GC, PAL and System.Native from a fixed memory window instead of reserved virtual memory; remove
//   once the GC OS interface supports platforms without virtual memory. See issue #430.
// The memory window of the embedded platforms (see embeddedmemory.h).
//
// The embedded platforms cannot reserve address space without backing it, so the memory of the GC (and of the PAL and
// System.Native) is a window where reserving only marks pages as taken. A page is either free, reserved or
// reserved and committed. Each embedded platform finds or allocates the window and maps its pages (see
// embeddedplatform.h): on Horizon, committing maps pages and decommitting gives them back to the system. Embedded
// platforms that cannot map memory at a chosen address allocate the whole window at startup (a flat window), and
// committing only marks and zeroes pages there.
//
// This file only depends on the C library and pthreads, so that the host tests can build it.

#include <pthread.h>
#include <stdlib.h>
#include <string.h>

#include "embeddedmemory.h"
#include "embeddedplatform.h"

#ifdef FEATURE_COMPACT_OBJECT_HEADERS
extern "C"
{
    uintptr_t g_embeddedHeapStart;
    size_t g_embeddedHeapBytes;
}
#endif

static const size_t PageSize = 0x1000;
static const size_t BitsPerWord = 32;

static uint32_t* s_reservedPages;
static uint32_t* s_committedPages;
static uintptr_t s_windowBase;
static size_t s_windowPageCount;
static pthread_mutex_t s_windowLock = PTHREAD_MUTEX_INITIALIZER;

static uintptr_t AlignUp(uintptr_t value, size_t alignment)
{
    return (value + alignment - 1) & ~(uintptr_t)(alignment - 1);
}

static bool IsPageSet(const uint32_t* pages, size_t page)
{
    return (pages[page / BitsPerWord] & (1u << (page % BitsPerWord))) != 0;
}

static void SetPages(uint32_t* pages, size_t first, size_t count, bool value)
{
    for (size_t page = first; page < first + count; page++)
    {
        uint32_t mask = 1u << (page % BitsPerWord);
        if (value)
            pages[page / BitsPerWord] |= mask;
        else
            pages[page / BitsPerWord] &= ~mask;
    }
}

static uintptr_t PageAddress(size_t page)
{
    return s_windowBase + page * PageSize;
}

static uintptr_t WindowEnd()
{
    return PageAddress(s_windowPageCount);
}

// The first page from the given one whose address has the given alignment.
static size_t AlignPage(size_t page, size_t alignment)
{
    return (AlignUp(PageAddress(page), alignment) - s_windowBase) / PageSize;
}

// Finds the first run of pages from *start up to end that are not in the given state.
static bool FindRun(size_t* start, size_t end, bool committed, size_t* runEnd)
{
    while (*start < end && IsPageSet(s_committedPages, *start) == committed)
    {
        (*start)++;
    }

    *runEnd = *start;
    while (*runEnd < end && IsPageSet(s_committedPages, *runEnd) != committed)
    {
        (*runEnd)++;
    }

    return *start < end;
}

static bool MapPages(size_t first, size_t count, bool map)
{
    size_t size = count * PageSize;
    if (!EmbeddedPlatformMapPages(PageAddress(first), size, map))
    {
        return false;
    }

    // The GC needs zeroed memory. Whether Horizon clears the pages it maps is not documented, and in a flat
    // window a decommitted page keeps what was written to it, for example by a stack overflow into a guard page.
    if (map)
    {
        memset((void*)PageAddress(first), 0, size);
    }

    return true;
}

// Maps or unmaps the pages of a range that are not yet in the requested state. The bitmap only changes
// at the end, so that a failed commit can find and unmap the runs it mapped.
static bool SetCommitted(size_t first, size_t count, bool commit)
{
    size_t runStart = first;
    size_t runEnd;
    for (; FindRun(&runStart, first + count, commit, &runEnd); runStart = runEnd)
    {
        if (!MapPages(runStart, runEnd - runStart, commit))
        {
            if (commit)
            {
                size_t undoEnd;
                for (size_t undoStart = first; FindRun(&undoStart, runStart, true, &undoEnd); undoStart = undoEnd)
                {
                    MapPages(undoStart, undoEnd - undoStart, false);
                }
            }
            else
            {
                SetPages(s_committedPages, first, runStart - first, false);
            }

            return false;
        }
    }

    SetPages(s_committedPages, first, count, commit);
    return true;
}

// Commits or decommits a reserved range of the window, and releases it if asked.
static bool ChangeRange(void* address, size_t size, bool commit, bool release)
{
    uintptr_t start = (uintptr_t)address;
    if ((start % PageSize) != 0 || start < s_windowBase || start >= WindowEnd() || size > WindowEnd() - start)
    {
        return false;
    }

    size_t first = (start - s_windowBase) / PageSize;
    size_t count = (size + PageSize - 1) / PageSize;

    pthread_mutex_lock(&s_windowLock);

    bool result = true;
    for (size_t page = first; page < first + count && result; page++)
    {
        result = IsPageSet(s_reservedPages, page);
    }

    result = result && SetCommitted(first, count, commit);
    if (result && release)
    {
        SetPages(s_reservedPages, first, count, false);
    }

    pthread_mutex_unlock(&s_windowLock);
    return result;
}

extern "C" bool EmbeddedInitializeWindow()
{
    uintptr_t base;
    size_t pageCount;
    if (!EmbeddedPlatformInitializeWindow(&base, &pageCount) || (base % PageSize) != 0 || pageCount == 0)
    {
        return false;
    }

    // Whole words, so that EmbeddedGetWindowCommitValues can count them.
    size_t words = (pageCount + BitsPerWord - 1) / BitsPerWord;
    uint32_t* reserved = (uint32_t*)calloc(words, sizeof(uint32_t));
    uint32_t* committed = (uint32_t*)calloc(words, sizeof(uint32_t));
    if (reserved == nullptr || committed == nullptr)
    {
        free(reserved);
        free(committed);
        return false;
    }

    s_reservedPages = reserved;
    s_committedPages = committed;
    s_windowBase = base;
    s_windowPageCount = pageCount;
#ifdef FEATURE_COMPACT_OBJECT_HEADERS
    g_embeddedHeapStart = base;
    g_embeddedHeapBytes = pageCount * PageSize;
#endif
    return true;
}

extern "C" size_t EmbeddedGetWindowSize()
{
    return s_windowPageCount * PageSize;
}

extern "C" uintptr_t EmbeddedGetWindowEnd()
{
    return WindowEnd();
}

extern "C" void* EmbeddedReserveMemory(size_t size, size_t alignment)
{
    if (size == 0 || size > s_windowPageCount * PageSize)
    {
        return nullptr;
    }

    size_t count = (size + PageSize - 1) / PageSize;
    if (alignment < PageSize)
    {
        alignment = PageSize;
    }

    pthread_mutex_lock(&s_windowLock);

    void* result = nullptr;
    size_t first = AlignPage(0, alignment);
    while (first + count <= s_windowPageCount)
    {
        size_t page = first;
        while (page < first + count && !IsPageSet(s_reservedPages, page))
        {
            page++;
        }

        if (page == first + count)
        {
            SetPages(s_reservedPages, first, count, true);
            result = (void*)PageAddress(first);
            break;
        }

        first = AlignPage(page + 1, alignment);
    }

    pthread_mutex_unlock(&s_windowLock);
    return result;
}

extern "C" bool EmbeddedReleaseMemory(void* address, size_t size)
{
    return ChangeRange(address, size, false, true);
}

extern "C" bool EmbeddedCommitMemory(void* address, size_t size)
{
    return ChangeRange(address, size, true, false);
}

extern "C" bool EmbeddedDecommitMemory(void* address, size_t size)
{
    return ChangeRange(address, size, false, false);
}

extern "C" void EmbeddedGetWindowCommitValues(uint64_t* limit, uint64_t* used)
{
    size_t committedPages = 0;
    pthread_mutex_lock(&s_windowLock);
    for (size_t word = 0; word < (s_windowPageCount + BitsPerWord - 1) / BitsPerWord; word++)
    {
        committedPages += __builtin_popcount(s_committedPages[word]);
    }
    pthread_mutex_unlock(&s_windowLock);

    *limit = (uint64_t)s_windowPageCount * PageSize;
    *used = (uint64_t)committedPages * PageSize;
}

// The host can size a flat window, like newlib's _newlib_heap_size_user.
extern "C" __attribute__((weak)) uint32_t _nativeaot_memory_size;

extern "C" size_t EmbeddedGetFlatWindowSize(size_t defaultSize)
{
    size_t size = &_nativeaot_memory_size != nullptr && _nativeaot_memory_size != 0 ? _nativeaot_memory_size : defaultSize;
#ifdef TARGET_NDS
    // NAOT-LLVM: Only the bitmaps need whole words. Rounding the backing
    // allocation to 32 pages wastes up to 124 KiB of a DS's 4 MiB.
    return AlignUp(size, PageSize);
#else
    return AlignUp(size, PageSize * BitsPerWord);
#endif
}
