// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <assert.h>
#include <setjmp.h>
#define OVERLAY_LITERAL_BYTES 4128
const unsigned char __MethodTable_String = 0;
static unsigned char literal_rom[OVERLAY_LITERAL_BYTES];
#define OVERLAY_TRACE_ENTRIES 8
#define LAYOUT_ID 123
// The test backend (overlay-backend.h in this directory) leaves storage to this file.
#include "../overlays.c"

static jmp_buf fault;
static bool corrupt;
static bool missing;
static unsigned last_read, literal_reads;

static _Noreturn void overlay_fail(unsigned reason)
{
    longjmp(fault, reason);
}

static bool overlay_read(uint32_t offset, uint32_t size, void* buffer)
{
    Bank b = {offset, size, 0};
    unsigned char* dest = buffer;
    last_read = b.size;
    if (b.offset >= 4 || b.size == SECTOR_BYTES)
    {
        literal_reads++;
        assert(b.offset + b.size <= OVERLAY_LITERAL_BYTES);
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
    literal_rom[510] = 0xa5;
    literal_rom[513] = 0x47;
    literal_rom[12] = 'D';
    literal_rom[14] = 'S';
    uint32_t header[2] = {2, 2166136261u};
    for (unsigned i = 12; i < 18; i++)
        header[1] = (header[1] ^ literal_rom[i]) * 16777619u;
    memcpy(literal_rom + 4, header, 8);
    void* literal = overlay_literal(4);
    assert(*(const void**)literal == &__MethodTable_String);
    assert(overlay_literal_count == 1 && literals[1]->length == 2 && literals[1]->chars[1] == 'S');
    assert(literal_reads == 1); // Header and payload shared a sector.
    unsigned char buf[12];
    assert(literal_read(508, sizeof(buf), buf) && literal_reads == 2);
    assert(!memcmp(buf, literal_rom + 508, sizeof(buf)));
    assert(literal_read(4096, 12, buf) && last_read == 32 && literal_reads == 3);
    assert(!literal_read(OVERLAY_LITERAL_BYTES-1, 2, buf));
    assert(!literal_read(UINT32_MAX, 1, buf));
    missing = true;
    assert(!literal_read(4, 8, buf));
    missing = false;
    assert(literal_read(4096, 8, buf) && literal_reads == 5);
    assert(overlay_literal(4) == literal && literal_reads == 5);
    for (unsigned n = 0; n < 128; n++)
    {
        Literal* tmp = reserve_literal(sizeof(Literal) + 2*(n+1));
        assert(tmp && !((uintptr_t)tmp % _Alignof(Literal)));
        memset(tmp, 0x7f, sizeof(Literal) + 2*(n+1));
    }
    assert(overlay_literal(4) == literal && literals[1]->chars[1] == 'S');
    assert(overlay_literal(0x02004000) == (void*)0x02004000);
    EXPECT_FAULT(13, overlay_literal(5));
    EXPECT_FAULT(13, overlay_literal(0xfffffffc));
    EXPECT_FAULT(3, overlay_literal(20));
    loading = false;
    return literal;
}

int main(void)
{
    // Both timestamps precede the current tick, one across wraparound.
    clockTick = 3;
    slots[0] = (Slot){1, 0, 1};
    slots[1] = (Slot){2, 0, UINT32_MAX};
#if PAGES_PER_SLOT > 1
    // A cold page run wins over either large slot when it fits. Pin the
    // page arena before testing wraparound between the two large slots.
    if (SMALL_COUNT * PAGES_PER_SLOT * PAGE_BYTES >= SLOT_BYTES)
        assert(victim(SLOT_BYTES) == SLOT_COUNT);
    for (unsigned i = SLOT_COUNT; i < TOTAL_SLOTS; i++)
        slots[i].pins = 1;
#endif
    assert(victim(SLOT_BYTES) == 1);
    slots[1].pins = 1;
    assert(victim(SLOT_BYTES) == 0);
    memset(slots, 0, sizeof slots);
    clockTick = 0;
    void* literal = test_literal();
    for (unsigned i = 0; i < BANK_COUNT; i++)
    {
        uint32_t hash = (2166136261u ^ i) * 16777619u;
#if OVERLAY_WORD_CHECKSUM
        hash *= 16777619u;
#else
        for (unsigned j = 1; j < 8; j++)
            hash *= 16777619u;
#endif
        overlay_directory[i] = (Bank){i, 8, hash};
    }
#ifdef TEST_PREFETCH
    // A speculative load must skip a young page anywhere in a run. At
    // saturation the fixed spill slots are off limits for small banks.
    unsigned firstPage = SLOT_COUNT + PAGES_PER_SLOT;
    clockTick = 100;
    for (unsigned i = SLOT_COUNT; i < TOTAL_SLOTS; i++)
        slots[i] = (Slot){1, 0, 99};
    assert(select_pages(8, TOTAL_SLOTS, 8) == TOTAL_SLOTS);
    slots[firstPage].recent = 80;
    assert(select_pages(SMALL_BYTES, TOTAL_SLOTS, 8) == TOTAL_SLOTS);
    slots[firstPage + 1].recent = 92;
    assert(select_pages(SMALL_BYTES, TOTAL_SLOTS, 8) == firstPage);
    slots[firstPage].pins++;
    assert(select_pages(SMALL_BYTES, TOTAL_SLOTS, 8) == TOTAL_SLOTS);
    memset(slots, 0, sizeof slots);
    clockTick = 0;
    uintptr_t entry = overlay_enter(0, 1);
    overlay_prefetch(4096);
    assert(!overlay_prefetched && overlay_leave() == 1);
    overlay_prefetch(1);
    assert(!overlay_prefetched && !location[1]);
    // No new hit on the anchor, no speculative I/O.
    overlay_prefetch(4096);
    assert(!overlay_prefetched);
    assert(overlay_enter(0, 2) == entry && overlay_leave() == 2);
    missing = true;
    overlay_prefetch(4096);
    assert(!location[1] && !loading && !overlay_prefetched);
    missing = false;
    assert(overlay_enter(0, 3) == entry && overlay_leave() == 3);
    corrupt = true;
    overlay_prefetch(4096);
    assert(!location[2] && !loading && !overlay_prefetched);
    corrupt = false;
    overlay_prefetch(0);
    assert(overlay_enter(0, 4) == entry && overlay_leave() == 4);
    overlay_prefetch(4096);
    assert(overlay_prefetched == 3 && overlay_prefetch_bytes == 24);
    unsigned installed = overlay_loads;
    for (unsigned i = 0; i < BANK_COUNT; i++)
    {
        uintptr_t target = overlay_enter(i, i);
        assert(*(unsigned char*)(target - 1) == i && overlay_leave() == i);
    }
    overlay_prefetch(4096);
    assert(overlay_loads == installed && !loading && !depth);

    // Revisit a completed plan after demand I/O, even if its anchor
    // remains the same. A tight budget can leave the prefix resident.
    slots[location[2] - 1].bank = 0;
    slots[location[3] - 1].bank = 0;
    location[2] = location[3] = 0;
    assert(overlay_enter(3, 5) && overlay_leave() == 5);
    assert(overlay_enter(0, 6) == entry && overlay_leave() == 6);
    overlay_prefetch(1);
    assert(!location[2] && slots[location[1] - 1].recent == clockTick);
    assert(overlay_enter(0, 7) == entry && overlay_leave() == 7);
    overlay_prefetch(4096);
    assert(location[2] && overlay_prefetched == 4 && overlay_loads == installed + 2);

    // In a repeating phase even a bank touched just once per step is
    // protected. Age across a counter wrap and check release on expiry.
    phase = 0;
    clockTick = UINT32_MAX - 3;
    memset(extraPages, 0, sizeof extraPages);
    for (unsigned s = SLOT_COUNT; s < TOTAL_SLOTS; s++)
        slots[s] = (Slot){1, 0, clockTick - 1};
    for (unsigned n = 0; n < 7; n++)
    {
        unsigned age = active_age(1, 2);
        assert(select_pages(8, TOTAL_SLOTS, age) == TOTAL_SLOTS);
        phase = 1;
        clockTick++;
    }
    assert(select_pages(8, TOTAL_SLOTS, active_age(1, 2)) != TOTAL_SLOTS);
    assert(active_age(2, 2) == 2);

    // Alternate busy one-page banks and gaps. No two-page run is free.
    // Move one bank without reading it again, including its entry table.
    memset(slots, 0, sizeof slots);
    memset(location, 0, sizeof location);
    memset(targets, 0, sizeof targets);
    for (unsigned i = SLOT_COUNT; i < firstPage; i++)
        slots[i].pins = 1;
    clockTick = 80;
    install(firstPage, 1, overlay_directory[1], 8);
    loading = false;
    install(firstPage + 2, 0, overlay_directory[0], 8);
    loading = false;
    install(firstPage + 3, 3, overlay_directory[3], 8);
    loading = false;
    slots[firstPage + 3].recent = 10;
    uintptr_t original = overlay_enter(1, 12);
    assert(overlay_leave() == 12);
    assert(overlay_enter(0, 13) && overlay_leave() == 13);
    assert(select_pages(SMALL_BYTES, TOTAL_SLOTS, 8) == TOTAL_SLOTS);
    slots[firstPage].pins = slots[firstPage + 2].pins = 1;
    assert(make_run(SMALL_BYTES, 8) == TOTAL_SLOTS);
    slots[firstPage].pins = slots[firstPage + 2].pins = 0;
    assert(make_run(SMALL_BYTES, 8) == firstPage);
    assert(!slots[firstPage].bank && !location[3] && location[1] == firstPage + 4);
    assert(location[0] == firstPage + 3);
    memset(address(firstPage), 0xff, PAGE_BYTES);
    installed = overlay_loads;
    uintptr_t moved = overlay_enter(1, 14);
    assert(moved == (uintptr_t)address(firstPage + 3) + 1 && moved != original);
    assert(*(unsigned char*)(moved - 1) == 1 && overlay_leave() == 14 && overlay_loads == installed);
    return 0;
#elif PAGES_PER_SLOT > 1 && SMALL_COUNT == 3
    // A two-page run can start on the last page of one slot and end
    // on the first page of the next. Neither neighbor may be overwritten.
    unsigned start = SLOT_COUNT;
    overlay_directory[2].size = SMALL_BYTES;
    for (unsigned j = 8; j < SMALL_BYTES; j += 4)
        overlay_directory[2].checksum *= 16777619u;
    // Fill the two trailing pages to exercise the exact four-page boundary.
    slots[start + 4].pins = slots[start + 5].pins = 1;
    uintptr_t firstPage = overlay_enter(1, 41);
    uintptr_t pair = overlay_enter(2, 42);
    uintptr_t lastPage = overlay_enter(3, 43);
    assert(firstPage == (uintptr_t)address(start) + 1);
    assert(pair == firstPage + PAGE_BYTES && lastPage == pair + SMALL_BYTES);
    assert(page_victim(PAGE_BYTES) == 0);
    assert(overlay_leave() == 43 && overlay_leave() == 42);
    slots[start + 3].pins++;
    assert(page_victim(SMALL_BYTES) == start + 1);
    assert(select_pages(SLOT_BYTES, TOTAL_SLOTS, 0) == TOTAL_SLOTS);
    slots[start + 3].pins--;
    assert(overlay_leave() == 41);
    // When the large slots have callers, try a run before suspending one.
    slots[0].pins = slots[1].pins = 1;
    slots[0].bank = slots[1].bank = 1;
    assert(victim(SLOT_BYTES) == start);
    slots[0] = slots[1] = (Slot){0};
    // Replacing multiple owners must also invalidate cached entry points.
    overlay_directory[0].size = SLOT_BYTES;
    for (unsigned j = 8; j < SLOT_BYTES; j += 4)
        overlay_directory[0].checksum *= 16777619u;
    install(start, 0, overlay_directory[0], SLOT_BYTES);
    loading = false;
    assert(!location[1] && !location[2] && !location[3]);
    assert(!slots[start + 1].bank && !extraPages[start + 1]);
    assert(overlay_enter(0, 50) == firstPage);
    unsigned reads = overlay_loads;
    assert(overlay_enter(2, 51) == (uintptr_t)address(0) + 1 && overlay_loads == reads + 1);
    assert(overlay_leave() == 51 && overlay_leave() == 50);
    return 0;
#elif PAGES_PER_SLOT > 1
    // At similar ages prefer cheap pages over a full small bank.
    overlay_directory[0].size = SMALL_BYTES;
    clockTick = 10;
    extraPages[SLOT_COUNT] = 1;
    slots[SLOT_COUNT] = (Slot){1, 0, 1};
    slots[SLOT_COUNT + PAGES_PER_SLOT] = (Slot){2, 0, 2};
    slots[SLOT_COUNT + PAGES_PER_SLOT + 1] = (Slot){3, 0, 3};
    assert(page_victim(PAGE_BYTES) == SLOT_COUNT + PAGES_PER_SLOT);
    slots[SLOT_COUNT].recent = UINT32_MAX - SMALL_BYTES;
    assert(page_victim(PAGE_BYTES) == SLOT_COUNT);
    memset(slots, 0, sizeof slots);
    clockTick = 0;
    memset(extraPages, 0, sizeof extraPages);
    overlay_directory[0].size = 8;
    // Force a small bank into the first fixed slot, leaving exactly
    // two available pages for subsequent callers.
    for (unsigned i = SLOT_COUNT; i < TOTAL_SLOTS; i++)
        slots[i].pins = 1;
    slots[1].pins = 1;
    uintptr_t root = overlay_enter(0, 40);
    assert(root == (uintptr_t)address(0) + 1);
    slots[SLOT_COUNT].pins = slots[SLOT_COUNT + 1].pins = 0;
    unsigned loads = overlay_loads, hits = overlay_hits;
    assert(overlay_enter(0, 49) == root);
    assert(overlay_hits == hits + 1 && overlay_loads == loads && slots[location[0]-1].pins == 2);
    assert(overlay_leave() == 49 && slots[location[0]-1].pins == 1);
    uintptr_t left = overlay_enter(1, 41);
    uintptr_t right = overlay_enter(2, 42);
    assert(right == left + PAGE_BYTES);
    assert(overlay_enter(3, 43) == root);
    assert(overlay_leave() == 43 && *(unsigned char*)(root-1) == 0);
    assert(*(unsigned char*)(left-1) == 1 && *(unsigned char*)(right-1) == 2);
    assert(overlay_leave() == 42 && overlay_leave() == 41);
    // A whole bank displaces both idle pages. No stale mapping may survive.
    overlay_directory[3].size = SMALL_BYTES;
    for (unsigned j = 8; j < SMALL_BYTES; j += 4)
        overlay_directory[3].checksum *= 16777619u;
    assert(overlay_enter(3, 44) == left);
    assert(!location[1] && !location[2]);
    assert(overlay_leave() == 44 && overlay_leave() == 40);

    // Re-enter a cached small caller, then suspend it under an oversized
    // child. A recursive call fits in the page arena. On return the old
    // code must be back at the fixed address with no second mapping.
    overlay_directory[1].size = SLOT_BYTES;
    for (unsigned j = 8; j < SLOT_BYTES; j += 4)
        overlay_directory[1].checksum *= 16777619u;
    slots[1].pins = 0;
    install(1, 2, overlay_directory[2], 8);
    loading = false;
    assert(overlay_enter(2, 49) == (uintptr_t)address(1) + 1);
    assert(overlay_enter(0, 50) == root);
    assert(overlay_enter(1, 51) == root);
    assert(overlay_enter(0, 52) == left);
    assert(overlay_leave() == 52 && location[0] == SLOT_COUNT + 1);
    assert(overlay_leave() == 51 && location[0] == 1 && !slots[SLOT_COUNT].bank);
    assert(*(unsigned char*)(root - 1) == 0);
    assert(overlay_enter(0, 53) == root && overlay_leave() == 53);
    assert(overlay_leave() == 50 && overlay_leave() == 49 && !depth);
    location[2] = slots[1].bank = 0;
    corrupt = true;
    EXPECT_FAULT(3, overlay_enter(2, 0));
    return 0;
#endif
    uintptr_t parent = overlay_enter(0, 123);
    for (unsigned i = 0; i < 10000; i++)
    {
        unsigned id = 1 + i % 3;
        uintptr_t entry = overlay_enter(id, i);
        assert(*(unsigned char*)(entry - 1) == id);
        assert(entry == overlay_enter(id, 77));
        assert(overlay_leave() == 77);
#if RESTORE_ON_RETURN
        unsigned other = id == 1 ? 2 : 1;
        assert(overlay_enter(other, 10) == parent);
        assert(*(unsigned char*)(parent - 1) == other);
        assert(overlay_enter(0, 20) == parent);
        assert(*(unsigned char*)(parent - 1) == 0);
        assert(overlay_leave() == 20 && *(unsigned char*)(parent - 1) == other);
        assert(overlay_leave() == 10 && *(unsigned char*)(parent - 1) == 0);
#else
        EXPECT_FAULT(1, overlay_enter(id == 1 ? 2 : 1, 10));
#endif
        assert(overlay_leave() == i);
        assert(location[0] && *(unsigned char*)(parent - 1) == 0);
    }
#if RESTORE_ON_RETURN
    assert(overlay_restores == 20000 && overlay_loads == 50001 && overlay_peak == 4);
#else
    assert(overlay_loads == 10001 && overlay_hits == 10000 && overlay_peak == 3);
#endif
    assert(overlay_layout == LAYOUT_ID && overlay_count == 8 && overlay_dropped);
    assert(overlay_events[0] == 0x80000000 && overlay_events[1] == 0x80000001 && overlay_events[2] == 1);
    assert(overlay_events[3] == 0x40000000);
    assert(overlay_leave() == 123 && !depth);
#if RESTORE_ON_RETURN && !SMALL_COUNT
    // The grandchild writes farther than the child. Both restorations
    // should read exactly the overwritten portion of their own bank.
    memset(slots, 0, sizeof slots);
    memset(location, 0, sizeof location);
    Bank initial[BANK_COUNT];
    memcpy(initial, overlay_directory, sizeof initial);
    for (unsigned id = 0; id < BANK_COUNT; id++)
    {
        unsigned size = id == 0 ? 128 : id == 3 ? 64 : 8;
        overlay_directory[id].size = size;
        for (unsigned j = 8; j < size; j++)
            overlay_directory[id].checksum *= 16777619u;
    }
    overlay_enter(0, 1);
    overlay_enter(1, 2);
    overlay_enter(2, 3);
    overlay_enter(1, 4);
    overlay_enter(3, 5);
    assert(overlay_leave() == 5 && last_read == 8);
    assert(overlay_leave() == 4);
    assert(overlay_leave() == 3 && last_read == 64);
    assert(overlay_leave() == 2 && overlay_leave() == 1);
    memcpy(overlay_directory, initial, sizeof initial);
    memset(slots, 0, sizeof slots);
    memset(location, 0, sizeof location);
#endif
#if SMALL_COUNT
    // Keep a full-size caller resident while small banks evict each other.
    assert(!location[3]);
    Bank saved = overlay_directory[3];
    overlay_directory[3].size = SLOT_BYTES;
    for (unsigned j = saved.size; j < SLOT_BYTES; j++)
        overlay_directory[3].checksum *= 16777619u;
    uintptr_t large = overlay_enter(3, 42);
    assert(location[3] && location[3] <= SLOT_COUNT);
    for (unsigned j = 0; j < 3; j++)
    {
        overlay_enter(j, j);
        assert(location[j] > SLOT_COUNT && overlay_leave() == j);
        assert(*(unsigned char*)(large - 1) == 3);
    }
    assert(overlay_leave() == 42);
    memset(slots, 0, sizeof slots);
    memset(location, 0, sizeof location);
    overlay_directory[3] = saved;
#endif
    assert(overlay_literal(4) == literal && overlay_literal_count == 1);
    EXPECT_FAULT(9, overlay_leave());
    for (unsigned i = 0; i < MAX_DEPTH; i++)
        overlay_enter(0, i);
    EXPECT_FAULT(5, overlay_enter(0, 0));
    while (depth)
        overlay_leave();
    overlay_directory[3].size = SLOT_BYTES + 1;
    EXPECT_FAULT(7, overlay_enter(3, 0));
    corrupt = true;
    EXPECT_FAULT(3, overlay_enter(2, 0));
    assert(!location[2]);
    EXPECT_FAULT(5, overlay_enter(0, 0));
    loading = false;
    missing = true;
    EXPECT_FAULT(2, overlay_enter(2, 0));
    assert(!location[2]);
}
