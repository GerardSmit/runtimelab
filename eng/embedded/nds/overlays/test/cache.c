// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <assert.h>
#include <setjmp.h>
#define NDS_OVERLAY_TEST
#define NDS_LITERAL_BYTES 32
const unsigned char __MethodTable_String = 0;
static unsigned char literal_rom[NDS_LITERAL_BYTES];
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
    if (b.offset >= 4)
    {
        assert(b.offset + b.size <= NDS_LITERAL_BYTES);
        memcpy(dest, literal_rom + b.offset, b.size);
        return !missing;
    }
    memset(dest, 0, b.size);
    dest[0] = b.offset + corrupt;
    return !missing;
}

#define EXPECT_FAULT(code, expression) do { \
    int reason = setjmp(fault); \
    if (!reason) { expression; assert(false); } \
    assert(reason == (code)); \
} while (0)

static void* test_literal(void)
{
    literal_rom[12] = 'D';
    literal_rom[14] = 'S';
    uint32_t header[2] = {2, 2166136261u};
    for (unsigned i = 12; i < 18; i++)
        header[1] = (header[1] ^ literal_rom[i]) * 16777619u;
    memcpy(literal_rom + 4, header, 8);
    void* literal = nds_literal(4);
    assert(*(const void**)literal == &__MethodTable_String);
    assert(nds_literal_count == 1 && literals[1]->length == 2 && literals[1]->chars[1] == 'S');
    assert(nds_literal(0x02004000) == (void*)0x02004000);
    EXPECT_FAULT(13, nds_literal(5));
    EXPECT_FAULT(13, nds_literal(0xfffffffc));
    EXPECT_FAULT(3, nds_literal(20));
    loading = false;
    return literal;
}

int main(void)
{
    // Both timestamps precede the current tick, one across wraparound.
    clockTick = 3;
    slots[0] = (Slot){1, 0, 1};
    slots[1] = (Slot){2, 0, UINT32_MAX};
    assert(victim(SLOT_BYTES) == 1);
    slots[1].pins = 1;
    assert(victim(SLOT_BYTES) == 0);
    memset(slots, 0, sizeof slots);
    clockTick = 0;
    void* literal = test_literal();
    for (unsigned i = 0; i < BANK_COUNT; i++)
    {
        uint32_t hash = (2166136261u ^ i) * 16777619u;
#if NDS_WORD_CHECKSUM
        hash *= 16777619u;
#else
        for (unsigned j = 1; j < 8; j++)
            hash *= 16777619u;
#endif
        nds_directory[i] = (Bank){i, 8, hash};
    }
#if PAGES_PER_SLOT > 1
    // Pin the spill lane, then both pages in the other slot. A fourth
    // nested call must borrow the spill lane and restore its exact address.
    uintptr_t root = nds_enter(0, 40);
    uintptr_t left = nds_enter(1, 41);
    uintptr_t right = nds_enter(2, 42);
    assert(right == left + PAGE_BYTES);
    assert(nds_enter(3, 43) == root);
    assert(nds_leave() == 43 && *(unsigned char*)(root-1) == 0);
    assert(*(unsigned char*)(left-1) == 1 && *(unsigned char*)(right-1) == 2);
    assert(nds_leave() == 42 && nds_leave() == 41);
    // A whole bank displaces both idle pages. No stale mapping may survive.
    nds_directory[3].size = SMALL_BYTES;
    for (unsigned j = 8; j < SMALL_BYTES; j += 4)
        nds_directory[3].checksum *= 16777619u;
    assert(nds_enter(3, 44) == left);
    assert(!location[1] && !location[2]);
    assert(nds_leave() == 44 && nds_leave() == 40);
    corrupt = true;
    EXPECT_FAULT(3, nds_enter(2, 0));
    return 0;
#endif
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
#if SMALL_COUNT
    // Keep a full-size caller resident while small banks evict each other.
    assert(!location[3]);
    Bank saved = nds_directory[3];
    nds_directory[3].size = SLOT_BYTES;
    for (unsigned j = saved.size; j < SLOT_BYTES; j++)
        nds_directory[3].checksum *= 16777619u;
    uintptr_t large = nds_enter(3, 42);
    assert(location[3] && location[3] <= SLOT_COUNT);
    for (unsigned j = 0; j < 3; j++)
    {
        nds_enter(j, j);
        assert(location[j] > SLOT_COUNT && nds_leave() == j);
        assert(*(unsigned char*)(large - 1) == 3);
    }
    assert(nds_leave() == 42);
    memset(slots, 0, sizeof slots);
    memset(location, 0, sizeof location);
    nds_directory[3] = saved;
#endif
    assert(nds_literal(4) == literal && nds_literal_count == 1);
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
