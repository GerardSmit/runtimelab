// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Tests of the embedded platforms' memory window (src/coreclr/gc/embedded/embeddedwindow.cpp), on a fake embedded
// platform whose window is a buffer and whose page mapping can be made to fail.

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "embeddedmemory.h"
#include "embeddedplatform.h"
#include "idlecollection.h"

static int s_failures;

#define CHECK(condition) \
    do { if (!(condition)) { fprintf(stderr, "%s:%d: check failed: %s\n", __FILE__, __LINE__, #condition); s_failures++; } } while (0)

static const size_t PageSize = 0x1000;
static const size_t WindowPages = 100; // not a whole number of bitmap words

alignas(0x10000) static uint8_t s_window[WindowPages * PageSize];
static bool s_mapped[WindowPages];
static int s_mapCalls;
static int s_failMapCall; // the 1-based map call that fails, or 0

static size_t PageOf(uintptr_t address)
{
    return (address - (uintptr_t)s_window) / PageSize;
}

// The fake embedded platform.
extern "C" bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount)
{
    *base = (uintptr_t)s_window;
    *pageCount = WindowPages;
    return true;
}

extern "C" bool EmbeddedPlatformMapPages(uintptr_t address, size_t size, bool map)
{
    s_mapCalls++;
    if (s_failMapCall != 0 && s_mapCalls == s_failMapCall)
    {
        return false;
    }

    for (size_t page = PageOf(address); page < PageOf(address + size); page++)
    {
        // A page is only mapped when it was not, and only unmapped when it was.
        CHECK(s_mapped[page] != map);
        s_mapped[page] = map;
    }
    return true;
}

static uint8_t* Page(size_t page)
{
    return s_window + page * PageSize;
}

static void ReservesAreAlignedAndDisjoint()
{
    uint8_t* first = (uint8_t*)EmbeddedReserveMemory(3 * PageSize, 0);
    uint8_t* aligned = (uint8_t*)EmbeddedReserveMemory(PageSize, 0x10000);
    uint8_t* second = (uint8_t*)EmbeddedReserveMemory(PageSize + 1, 0);

    CHECK(first == Page(0));
    CHECK(aligned == Page(16));
    CHECK(((uintptr_t)aligned % 0x10000) == 0);
    // The pages between the first reserve and the aligned one are still free.
    CHECK(second == Page(3));

    CHECK(EmbeddedReleaseMemory(first, 3 * PageSize));
    CHECK(EmbeddedReleaseMemory(aligned, PageSize));
    CHECK(EmbeddedReleaseMemory(second, 2 * PageSize));

    // Too large or empty.
    CHECK(EmbeddedReserveMemory(WindowPages * PageSize + 1, 0) == nullptr);
    CHECK(EmbeddedReserveMemory(0, 0) == nullptr);

    // The whole window, then nothing else fits.
    void* all = EmbeddedReserveMemory(WindowPages * PageSize, 0);
    CHECK(all == s_window);
    CHECK(EmbeddedReserveMemory(PageSize, 0) == nullptr);
    CHECK(EmbeddedReleaseMemory(all, WindowPages * PageSize));
}

static void PartialReleaseFreesOnlyThoseRanges()
{
    uint8_t* range = (uint8_t*)EmbeddedReserveMemory(8 * PageSize, 0);
    CHECK(range == Page(0));
    CHECK(EmbeddedCommitMemory(range, 8 * PageSize));

    // Release the middle two pages: they are unmapped and can be reserved again.
    CHECK(EmbeddedReleaseMemory(range + 3 * PageSize, 2 * PageSize));
    CHECK(!s_mapped[3] && !s_mapped[4] && s_mapped[2] && s_mapped[5]);
    CHECK(EmbeddedReserveMemory(2 * PageSize, 0) == range + 3 * PageSize);
    CHECK(EmbeddedReleaseMemory(range + 3 * PageSize, 2 * PageSize));

    // A range that is not reserved, outside the window or not page aligned cannot change.
    CHECK(!EmbeddedReleaseMemory(range + 3 * PageSize, PageSize));
    CHECK(!EmbeddedCommitMemory(range + 2 * PageSize, 3 * PageSize));
    CHECK(!EmbeddedCommitMemory(range + 1, PageSize));
    CHECK(!EmbeddedCommitMemory(s_window + sizeof(s_window), PageSize));
    CHECK(!EmbeddedCommitMemory(range, (WindowPages + 1) * PageSize));

    CHECK(EmbeddedReleaseMemory(range, 3 * PageSize));
    CHECK(EmbeddedReleaseMemory(range + 5 * PageSize, 3 * PageSize));
    for (size_t page = 0; page < WindowPages; page++)
    {
        CHECK(!s_mapped[page]);
    }
}

static void FailedCommitRollsBack()
{
    uint8_t* range = (uint8_t*)EmbeddedReserveMemory(10 * PageSize, 0);
    CHECK(range == Page(0));

    // Pages 2-3 and 6 are committed already, so committing 0-9 maps the runs 0-1, 4-5 and 7-9.
    CHECK(EmbeddedCommitMemory(range + 2 * PageSize, 2 * PageSize));
    CHECK(EmbeddedCommitMemory(range + 6 * PageSize, PageSize));
    memset(range + 2 * PageSize, 0xAB, PageSize);

    // The third run fails: the first two runs are unmapped again, and the pages that were committed before stay
    // committed, with their contents.
    s_mapCalls = 0;
    s_failMapCall = 3;
    CHECK(!EmbeddedCommitMemory(range, 10 * PageSize));
    s_failMapCall = 0;
    for (size_t page = 0; page < 10; page++)
    {
        CHECK(s_mapped[page] == (page == 2 || page == 3 || page == 6));
    }
    CHECK(range[2 * PageSize] == 0xAB);

    uint64_t limit, used;
    EmbeddedGetWindowCommitValues(&limit, &used);
    CHECK(limit == WindowPages * PageSize);
    CHECK(used == 3 * PageSize);

    // The commit succeeds once the mapping does.
    CHECK(EmbeddedCommitMemory(range, 10 * PageSize));
    EmbeddedGetWindowCommitValues(&limit, &used);
    CHECK(used == 10 * PageSize);
    CHECK(range[2 * PageSize] == 0xAB);

    CHECK(EmbeddedReleaseMemory(range, 10 * PageSize));
    EmbeddedGetWindowCommitValues(&limit, &used);
    CHECK(used == 0);
}

static void RecommittedPagesAreZero()
{
    uint8_t* range = (uint8_t*)EmbeddedReserveMemory(2 * PageSize, 0);
    CHECK(EmbeddedCommitMemory(range, 2 * PageSize));
    memset(range, 0xCD, 2 * PageSize);

    // The fake keeps the bytes of an unmapped page, like a flat window.
    CHECK(EmbeddedDecommitMemory(range + PageSize, PageSize));
    CHECK(EmbeddedCommitMemory(range, 2 * PageSize));
    CHECK(range[0] == 0xCD);
    for (size_t offset = PageSize; offset < 2 * PageSize; offset++)
    {
        if (range[offset] != 0)
        {
            CHECK(range[offset] == 0);
            break;
        }
    }

    CHECK(EmbeddedReleaseMemory(range, 2 * PageSize));
}

static void FlatWindowSizeIsPageAligned()
{
#ifdef TARGET_NDS
    CHECK(EmbeddedGetFlatWindowSize(PageSize) == PageSize);
    CHECK(EmbeddedGetFlatWindowSize(PageSize + 1) == 2 * PageSize);
    CHECK(EmbeddedGetFlatWindowSize(928 * 1024) == 928 * 1024);
#else
    CHECK(EmbeddedGetFlatWindowSize(PageSize) == 32 * PageSize);
    CHECK(EmbeddedGetFlatWindowSize(33 * PageSize) == 64 * PageSize);
#endif
    CHECK(EmbeddedGetFlatWindowSize(64 * PageSize) == 64 * PageSize);
}

static void IdleCollectionRespectsFrameBudget()
{
    const uint32_t nursery = 80 * 1024;
    const uint32_t percent = 85;
    const uint64_t trigger = 68 * 1024;
    EmbeddedIdleCollection state = {};

    CHECK(!state.Due(trigger - 1, 1, nursery, percent, true));
    CHECK(!state.Due(trigger, 1, nursery, percent, false));
    CHECK(state.Due(trigger, 1, nursery, percent, true));
    state.Collected(trigger, 2);
    // Discarding an unused allocation context can decrease the total.
    CHECK(!state.Due(trigger - 4096, 2, nursery, percent, true));
    CHECK(!state.Due(trigger * 2 - 1, 2, nursery, percent, true));
    CHECK(state.Due(trigger * 2, 2, nursery, percent, true));

    // A collection on a busy frame resets the interval. Use both sides of
    // the 32-bit boundary to catch truncation on the ARM9.
    const uint64_t beforeWrap = (uint64_t)UINT32_MAX - 100;
    CHECK(!state.Due(beforeWrap, 3, nursery, percent, false));
    CHECK(!state.Due(beforeWrap + 1024, 3, nursery, percent, true));
    CHECK(state.Due(beforeWrap + trigger, 3, nursery, percent, true));
    CHECK(!state.Due(beforeWrap + trigger, 3, 0, percent, true));

    // Zero is a valid collection count, including after a wrap.
    EmbeddedIdleCollection fresh = {};
    CHECK(!fresh.Due(trigger, 0, nursery, percent, false));
    CHECK(!fresh.Due(trigger + 1, 1, nursery, percent, true));
    CHECK(fresh.Due(trigger * 2 + 1, 1, nursery, percent, true));
    fresh.Collected(trigger, UINT32_MAX);
    CHECK(!fresh.Due(trigger * 2, 0, nursery, percent, true));
    CHECK(!fresh.Due(trigger * 3, 1, nursery, percent, true));

    // Each console picks its own threshold.
    EmbeddedIdleCollection half = {};
    CHECK(!half.Due(0, 0, nursery, 50, true));
    CHECK(!half.Due(nursery / 2 - 1, 0, nursery, 50, true));
    CHECK(half.Due(nursery / 2, 0, nursery, 50, true));
}

int main()
{
    CHECK(EmbeddedInitializeWindow());
    CHECK(EmbeddedGetWindowSize() == WindowPages * PageSize);
    CHECK(EmbeddedGetWindowEnd() == (uintptr_t)s_window + sizeof(s_window));

    ReservesAreAlignedAndDisjoint();
    PartialReleaseFreesOnlyThoseRanges();
    FailedCommitRollsBack();
    RecommittedPagesAreZero();
    FlatWindowSizeIsPageAligned();
    IdleCollectionRespectsFrameBudget();

    if (s_failures != 0)
    {
        fprintf(stderr, "%d checks failed\n", s_failures);
        return 1;
    }
    printf("embeddedwindow_tests passed\n");
    return 0;
}
