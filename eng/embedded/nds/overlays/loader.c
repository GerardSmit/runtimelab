// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <stdint.h>
#include <stdbool.h>
#include <string.h>
#ifndef NDS_OVERLAY_TEST
#include <nds.h>
#include <calico/nds/nitrorom.h>
#include <calico/arm/cache.h>
#endif

typedef struct { uint32_t offset, size, checksum; } Bank;
#include "layout.h"

#if BANK_COUNT <= UINT16_MAX && MAX_DEPTH <= UINT16_MAX
typedef struct { uint16_t bank, pins; unsigned recent; } Slot;
#else
typedef struct { uint32_t bank, pins; unsigned recent; } Slot;
#endif

#if defined(ARM9) && !defined(NDS_OVERLAY_TEST) && PAGES_PER_SLOT > 1
#define GATE_CODE __attribute__((section(".itcm.nds_overlay")))
#else
#define GATE_CODE
#endif

typedef struct
{
    uintptr_t caller;
    uint16_t slot;
#if RESTORE_ON_RETURN
    uint16_t pins;
    unsigned suspended;
#endif
} Activation;

// Patched by the packer after resident addresses have been resolved.
#ifndef NDS_OVERLAY_TEST
const volatile Bank nds_directory[BANK_COUNT] = {{0x4b4e4142}};
#else
static Bank nds_directory[BANK_COUNT];
static bool read_bank(Bank b, unsigned char* dest);
static _Noreturn void fail(unsigned reason);
#endif
static _Alignas(32) unsigned char code[SLOT_COUNT][SLOT_BYTES];
#ifndef SMALL_COUNT
#define SMALL_COUNT 0
#endif
#if SMALL_COUNT
static _Alignas(32) unsigned char smallCode[SMALL_COUNT][SMALL_BYTES];
#endif
#ifndef PAGES_PER_SLOT
#define PAGES_PER_SLOT 1
#endif
#define TOTAL_SLOTS (SLOT_COUNT + SMALL_COUNT * PAGES_PER_SLOT)
#define PAGE_BYTES ((SMALL_BYTES / PAGES_PER_SLOT) & ~31u)
#if SMALL_COUNT
#define IS_LOCKED(id) false /* Mixed layouts prohibit preloading. */
#else
#define IS_LOCKED(id) locked[id]
#endif

static unsigned char* address(unsigned slot)
{
#if SMALL_COUNT
    if (slot >= SLOT_COUNT)
        return smallCode[(slot - SLOT_COUNT) / PAGES_PER_SLOT] +
               ((slot - SLOT_COUNT) % PAGES_PER_SLOT) * PAGE_BYTES;
#endif
    return code[slot];
}

static Activation stack[MAX_DEPTH];
static Slot slots[TOTAL_SLOTS];
static uint8_t location[BANK_COUNT]; // 1-based, zero means absent
_Static_assert(TOTAL_SLOTS <= UINT8_MAX, "overlay location overflow");
static unsigned depth, clockTick;
static bool loading;
volatile unsigned nds_loads, nds_hits, nds_peak, nds_fault;
#if RESTORE_ON_RETURN
volatile unsigned nds_restores;
#endif

#if NDS_TRACE_ENTRIES
// Keep the first events in order. Never silently lose a prefix or accept
// a truncated trace as an exact replay. Bit 31 marks a miss, 30 a return.
volatile unsigned nds_events[NDS_TRACE_ENTRIES], nds_count, nds_dropped;
volatile unsigned nds_layout;
static void record(unsigned event)
{
    nds_layout = LAYOUT_ID;
    if (nds_count < NDS_TRACE_ENTRIES)
        nds_events[nds_count++] = event;
    else
        nds_dropped = 1;
}
#else
#define record(event) ((void)0)
#endif

#ifndef NDS_OVERLAY_TEST
static NitroRom* rom;
static Thread* owner;
static int file;
static unsigned length;

static bool read_bank(Bank b, unsigned char* dest)
{
    if (!rom)
    {
        rom = nitroromGetSelf();
        if (!rom)
            return false;
        file = nitroromResolvePath(rom, NITROROM_ROOT_DIR, "banks.bin");
        if (file < 0 || file >= rom->num_files)
            return false;
        length = nitroromGetFileSize(rom, file);
    }
    return b.offset <= length && b.size <= length - b.offset &&
           nitroromReadFile(rom, file, b.offset, dest, b.size);
}

static _Noreturn void fail(unsigned reason)
{
    nds_fault = reason;
    for (;;)
        __asm__ volatile ("nop");
}
#endif

#if NDS_LITERAL_BYTES
#include <stdlib.h>

// The DS host uses the non-moving, GC-disabled runtime. Strings contain no
// managed references. Keep the sync word immediately before the object and
// retain each instance for the lifetime of the program, including bank evictions.
typedef struct Literal
{
    struct Literal* next;
    uint32_t token, sync;
    const void* type;
    uint32_t length;
    uint16_t chars[];
} Literal;
extern const unsigned char __MethodTable_String;
static Literal* literals[128];
volatile unsigned nds_literal_count, nds_literal_bytes;

void* nds_literal(uintptr_t token)
{
    if (token >= 0x02000000 && token < 0x02380000)
        return (void*)token; // Also referenced from resident data.
#ifndef NDS_OVERLAY_TEST
    unsigned mode;
    __asm__ volatile ("mrs %0, cpsr" : "=r"(mode));
    if (((mode & 31) != 31 && (mode & 31) != 16) || (owner && owner != threadGetSelf()))
        fail(4);
    owner = threadGetSelf();
#endif
    if (loading || token < 4 || (token & 3) || token > NDS_LITERAL_BYTES - 8)
        fail(13);
    Literal** bucket = &literals[(token >> 2) % 128];
    for (Literal* p = *bucket; p; p = p->next)
        if (p->token == token)
            return &p->type;
    loading = true;
    uint32_t header[2];
    if (!read_bank((Bank){token, 8, 0}, (unsigned char*)header) ||
        header[0] >= (NDS_LITERAL_BYTES - token - 8) / 2)
        fail(13);
    unsigned bytes = (header[0] + 1) * 2;
    Literal* p = malloc(sizeof(Literal) + bytes);
    if (!p)
        fail(14);
    unsigned char* text = (unsigned char*)p->chars;
    if (!read_bank((Bank){token + 8, bytes, 0}, text))
        fail(2);
    uint32_t hash = 2166136261u;
    for (unsigned i = 0; i < bytes; i++)
        hash = (hash ^ text[i]) * 16777619u;
    if (hash != header[1] || p->chars[header[0]])
        fail(3);
    p->token = token;
    p->sync = 0;
    p->type = &__MethodTable_String;
    p->length = header[0];
    p->next = *bucket;
    *bucket = p;
    nds_literal_count++;
    nds_literal_bytes += sizeof(Literal) + bytes;
    loading = false;
    return &p->type;
}
#endif

#if PAGES_PER_SLOT > 1
// A slot holds one whole bank or independent pages. Keep the first
// small slot whole so saturation can always spill one caller in LIFO
// order, even if every other slot contains several active methods.
static unsigned page_victim(unsigned size)
{
    unsigned best = SLOT_COUNT, oldest = 0;
    bool found = false;
    for (unsigned base = SLOT_COUNT; base < TOTAL_SLOTS; base += PAGES_PER_SLOT)
    {
        bool whole = base == SLOT_COUNT ||
            (slots[base].bank && nds_directory[slots[base].bank - 1].size > PAGE_BYTES);
        unsigned count = whole ? 1 : PAGES_PER_SLOT;
        bool individual = size <= PAGE_BYTES && !whole;
        unsigned youngest = UINT32_MAX;
        for (unsigned j = 0; j < count; j++)
        {
            unsigned i = base + j;
            if (slots[i].pins)
            {
                if (!individual)
                    break;
                continue;
            }
            unsigned age = slots[i].bank ? clockTick - slots[i].recent : UINT32_MAX;
            if (!individual)
            {
                if (age < youngest)
                    youngest = age;
                if (j + 1 != count)
                    continue;
                i = base;
                age = youngest;
            }
            if (!found || age > oldest)
            {
                best = i;
                oldest = age;
                found = true;
                if (age == UINT32_MAX)
                    return best;
            }
        }
    }
    return best;
}
#endif

static __attribute__((noinline)) unsigned victim(unsigned size)
{
    unsigned begin = 0, count = SLOT_COUNT;
#if SMALL_COUNT
    if (size <= SMALL_BYTES)
    {
#if PAGES_PER_SLOT > 1
        return page_victim(size);
#else
        begin = SLOT_COUNT;
        count = SMALL_COUNT;
#endif
    }
#else
    (void)size;
#endif
    // Scan only this size class. Unsigned subtraction tolerates tick wrap.
    // Age affects eviction order only, never pin or lock eligibility.
    unsigned best = TOTAL_SLOTS, oldest = 0;
    for (unsigned i = begin; i < begin + count; i++)
    {
        if (!slots[i].bank)
            return i;
        if (slots[i].pins || IS_LOCKED(slots[i].bank - 1))
            continue;
        unsigned age = clockTick - slots[i].recent;
        if (best == TOTAL_SLOTS || age > oldest)
        {
            best = i;
            oldest = age;
        }
    }
    if (best != TOTAL_SLOTS)
        return best;
#if RESTORE_ON_RETURN
    // At saturation every unlocked slot has live callers. Use the same
    // lane until the nested chain unwinds. Other pinned slots stay intact.
    for (unsigned s = begin; s < begin + count; s++)
        if (!IS_LOCKED(slots[s].bank - 1))
            return s;
#endif
    fail(1);
}

static void install(unsigned s, unsigned id, Bank b)
{
    loading = true;
    if (!b.size || b.size > SLOT_BYTES || location[id] || s >= TOTAL_SLOTS)
        fail(12);
#if SMALL_COUNT
    if ((s >= SLOT_COUNT) != (b.size <= SMALL_BYTES))
        fail(12);
#if PAGES_PER_SLOT > 1
    if (s >= SLOT_COUNT && b.size > PAGE_BYTES)
    {
        if ((s - SLOT_COUNT) % PAGES_PER_SLOT)
            fail(12);
        for (unsigned i = s + 1; i < s + PAGES_PER_SLOT; i++)
        {
            if (slots[i].pins)
                fail(12);
            if (slots[i].bank)
                location[slots[i].bank - 1] = 0;
            slots[i].bank = 0;
        }
    }
#endif
#endif
    if (slots[s].bank)
        location[slots[s].bank - 1] = 0;
    slots[s].bank = 0;
    unsigned char* dest = address(s);
    if (!read_bank(b, dest))
        fail(2);
    uint32_t hash = 2166136261u;
    unsigned i = 0;
#if NDS_WORD_CHECKSUM
    // Bank code and entry offsets are both little-endian, word aligned.
    if (b.size & 3)
        fail(12);
    for (; i < b.size; i += 4)
    {
        uint32_t word;
        memcpy(&word, __builtin_assume_aligned(dest + i, 4), sizeof(word));
        hash = (hash ^ word) * 16777619u;
    }
#else
    // The ARM9 size-optimized build otherwise branches for every byte.
    // Keep the byte order and the tail identical to the packer.
    for (; b.size - i >= 8; i += 8)
    {
        hash = (hash ^ dest[i + 0]) * 16777619u;
        hash = (hash ^ dest[i + 1]) * 16777619u;
        hash = (hash ^ dest[i + 2]) * 16777619u;
        hash = (hash ^ dest[i + 3]) * 16777619u;
        hash = (hash ^ dest[i + 4]) * 16777619u;
        hash = (hash ^ dest[i + 5]) * 16777619u;
        hash = (hash ^ dest[i + 6]) * 16777619u;
        hash = (hash ^ dest[i + 7]) * 16777619u;
    }
    for (; i < b.size; i++)
        hash = (hash ^ dest[i]) * 16777619u;
#endif
    if (hash != b.checksum)
        fail(3);
    unsigned span = (b.size + 31u) & ~31u;
    armDCacheFlush(dest, span);
    armICacheInvalidate(dest, span);
    (void)span;
    slots[s].bank = id + 1;
    location[id] = s + 1;
    nds_loads++;
}

void nds_preload(void)
{
    if (depth || loading)
        fail(11);
    for (unsigned id = 0; id < BANK_COUNT; id++)
    {
        if (!IS_LOCKED(id) || location[id])
            continue;
        Bank b = nds_directory[id];
        if (!b.size || b.size > SLOT_BYTES)
            fail(7);
        unsigned s = victim(b.size);
        if (slots[s].pins)
            fail(11);
        install(s, id, b);
        loading = false;
    }
}

GATE_CODE uintptr_t nds_enter(unsigned index, uintptr_t caller)
{
#ifndef NDS_OVERLAY_TEST
    unsigned mode;
    __asm__ volatile ("mrs %0, cpsr" : "=r"(mode));
    if (((mode & 31) != 31 && (mode & 31) != 16) || (owner && owner != threadGetSelf()))
        fail(4);
    owner = threadGetSelf();
#endif
    if (loading || depth >= MAX_DEPTH || index >= ENTRY_COUNT)
        fail(5);
    // Profile-packed gates start with a short, directly indexed hot prefix.
    unsigned id = 0, end = BANK_COUNT;
#ifdef PREFIX_COUNT
    if (index < PREFIX_COUNT)
    {
        id = prefix_bank[index];
        end = id + 1;
    }
#endif
    while (id + 1 < end)
    {
        unsigned mid = id + (end - id) / 2;
        if (first[mid] <= index)
            id = mid;
        else
            end = mid;
    }
    if (index < first[id] || index >= first[id+1])
        fail(6);
    Bank b = nds_directory[id];
    unsigned count = first[id+1] - first[id];
    if (b.size > SLOT_BYTES || count >= b.size / 4u)
        fail(7);
    unsigned s;
    Activation frame = {.caller = caller};
    record(index | (location[id] ? 0u : 0x80000000u));
    if (location[id])
    {
        s = location[id] - 1;
        if (s >= TOTAL_SLOTS || slots[s].bank != id + 1u)
            fail(8);
        nds_hits++;
    }
    else
    {
        s = victim(b.size);
#if RESTORE_ON_RETURN
        if (slots[s].pins)
        {
            frame.suspended = slots[s].bank;
            frame.pins = slots[s].pins;
            slots[s].pins = 0;
        }
#endif
        install(s, id, b);
    }
    unsigned limit = b.size - 4u * count;
    uint32_t offset;
    memcpy(&offset, address(s) + limit + 4u * (index - first[id]), sizeof(offset));
    if ((offset & 3) || offset >= limit)
        fail(7);
    slots[s].pins++;
    slots[s].recent = ++clockTick;
    frame.slot = s;
    stack[depth++] = frame;
    if (depth > nds_peak)
        nds_peak = depth;
    loading = false;
    return (uintptr_t)(address(s) + offset) | 1;
}

GATE_CODE uintptr_t nds_leave(void)
{
    if (loading || !depth)
        fail(9);
    Activation a = stack[--depth];
    if (a.slot >= TOTAL_SLOTS || !slots[a.slot].pins)
        fail(10);
    slots[a.slot].pins--;
#if RESTORE_ON_RETURN
    if (a.suspended)
    {
        unsigned id = a.suspended - 1;
        if (slots[a.slot].pins || id >= BANK_COUNT || !a.pins)
            fail(13);
        install(a.slot, id, nds_directory[id]);
        slots[a.slot].pins = a.pins;
        slots[a.slot].recent = ++clockTick;
        nds_restores++;
        loading = false;
    }
#endif
    record(0x40000000u);
    return a.caller;
}
