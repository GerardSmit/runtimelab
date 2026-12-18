// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <assert.h>
#include <setjmp.h>
#define NDS_OVERLAY_TEST
#define NDS_TRACE_ENTRIES 8
#define LAYOUT_ID 123
#define armDCacheFlush(dest, size) ((void)0)
#define armICacheInvalidate(dest, size) ((void)0)
#include "../loader.c"

static jmp_buf fault;
static bool corrupt;
static bool missing;

static _Noreturn void fail(unsigned reason)
{
    longjmp(fault, reason);
}

static bool read_bank(Bank b, unsigned char* dest)
{
    dest[0] = b.offset + corrupt;
    return !missing;
}

#define EXPECT_FAULT(code, expression) do { \
    int reason = setjmp(fault); \
    if (!reason) { expression; assert(false); } \
    assert(reason == (code)); \
} while (0)

int main(void)
{
    for (unsigned i = 0; i < BANK_COUNT; i++)
    {
        uint32_t hash = (2166136261u ^ i) * 16777619u;
        for (unsigned j = 1; j < 8; j++)
            hash *= 16777619u;
        nds_directory[i] = (Bank){i, 8, hash};
    }
    uintptr_t parent = nds_enter(0, 123);
    for (unsigned i = 0; i < 10000; i++)
    {
        unsigned id = 1 + i % 3;
        uintptr_t entry = nds_enter(id, i);
        assert(*(unsigned char*)(entry - 1) == id);
        assert(entry == nds_enter(id, 77));
        assert(nds_leave() == 77);
#if RESTORE_ON_RETURN
        unsigned other = id == 1 ? 2 : 1;
        assert(nds_enter(other, 10) == parent);
        assert(*(unsigned char*)(parent - 1) == other);
        assert(nds_enter(0, 20) == parent);
        assert(*(unsigned char*)(parent - 1) == 0);
        assert(nds_leave() == 20 && *(unsigned char*)(parent - 1) == other);
        assert(nds_leave() == 10 && *(unsigned char*)(parent - 1) == 0);
#else
        EXPECT_FAULT(1, nds_enter(id == 1 ? 2 : 1, 10));
#endif
        assert(nds_leave() == i);
        assert(location[0] && *(unsigned char*)(parent - 1) == 0);
    }
#if RESTORE_ON_RETURN
    assert(nds_restores == 20000 && nds_loads == 50001 && nds_peak == 4);
#else
    assert(nds_loads == 10001 && nds_hits == 10000 && nds_peak == 3);
#endif
    assert(nds_layout == LAYOUT_ID && nds_count == 8 && nds_dropped);
    assert(nds_events[0] == 0x80000000 && nds_events[1] == 0x80000001 && nds_events[2] == 1);
    assert(nds_events[3] == 0x40000000);
    assert(nds_leave() == 123 && !depth);
    EXPECT_FAULT(9, nds_leave());
    for (unsigned i = 0; i < MAX_DEPTH; i++)
        nds_enter(0, i);
    EXPECT_FAULT(5, nds_enter(0, 0));
    while (depth)
        nds_leave();
    nds_directory[3].size = SLOT_BYTES + 1;
    EXPECT_FAULT(7, nds_enter(3, 0));
    corrupt = true;
    EXPECT_FAULT(3, nds_enter(2, 0));
    assert(!location[2]);
    EXPECT_FAULT(5, nds_enter(0, 0));
    loading = false;
    missing = true;
    EXPECT_FAULT(2, nds_enter(2, 0));
    assert(!location[2]);
}
