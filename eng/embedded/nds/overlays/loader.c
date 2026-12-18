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

typedef struct { uint32_t bank, offset; } Entry;
typedef struct { uint32_t offset, size, checksum; } Bank;
typedef struct { uint32_t bank, pins; bool used; } Slot;
typedef struct { uintptr_t caller; unsigned slot; } Activation;

#include "layout.h"

// Patched by the packer after resident addresses have been resolved.
#ifndef NDS_OVERLAY_TEST
const volatile Bank nds_directory[BANK_COUNT] = {{0x4b4e4142}};
#else
static Bank nds_directory[BANK_COUNT];
static bool read_bank(Bank b, unsigned char* dest);
static _Noreturn void fail(unsigned reason);
#endif
static _Alignas(32) unsigned char code[SLOT_COUNT][SLOT_BYTES];
static Activation stack[MAX_DEPTH];
static Slot slots[SLOT_COUNT];
static unsigned location[BANK_COUNT]; // 1-based, zero means absent
static unsigned depth, hand;
static bool loading;
volatile unsigned nds_loads, nds_hits, nds_peak, nds_fault;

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

static unsigned victim(void)
{
    for (unsigned i = 0; i < SLOT_COUNT; i++)
        if (!slots[i].bank)
            return i;
    for (unsigned i = 0; i < 2 * SLOT_COUNT; i++)
    {
        unsigned s = hand;
        hand = (hand + 1 == SLOT_COUNT) ? 0 : hand + 1;
        if (slots[s].pins || locked[slots[s].bank - 1])
            continue;
        if (!slots[s].used)
            return s;
        slots[s].used = false;
    }
    fail(1);
}

static unsigned load(unsigned id, Bank b)
{
    unsigned s = victim();
    loading = true;
    if (slots[s].bank)
        location[slots[s].bank - 1] = 0;
    slots[s].bank = 0;
    unsigned char* dest = code[s];
    memset(dest, 0, SLOT_BYTES);
    if (!read_bank(b, dest))
        fail(2);
    uint32_t hash = 2166136261u;
    for (unsigned i = 0; i < b.size; i++)
        hash = (hash ^ dest[i]) * 16777619u;
    if (hash != b.checksum)
        fail(3);
    armDCacheFlush(dest, SLOT_BYTES);
    armICacheInvalidate(dest, SLOT_BYTES);
    slots[s].bank = id + 1;
    location[id] = s + 1;
    nds_loads++;
    return s;
}

void nds_preload(void)
{
    if (depth || loading)
        fail(11);
    for (unsigned id = 0; id < BANK_COUNT; id++)
    {
        if (!locked[id] || location[id])
            continue;
        Bank b = nds_directory[id];
        if (!b.size || b.size > SLOT_BYTES)
            fail(7);
        load(id, b);
        loading = false;
    }
}

uintptr_t nds_enter(unsigned index, uintptr_t caller)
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
    Entry e = entries[index];
    if (e.bank >= BANK_COUNT)
        fail(6);
    Bank b = nds_directory[e.bank];
    if (b.size > SLOT_BYTES || e.offset >= b.size || (e.offset & 3))
        fail(7);
    unsigned s;
    record(index | (location[e.bank] ? 0u : 0x80000000u));
    if (location[e.bank])
    {
        s = location[e.bank] - 1;
        if (s >= SLOT_COUNT || slots[s].bank != e.bank + 1)
            fail(8);
        nds_hits++;
    }
    else
        s = load(e.bank, b);
    slots[s].pins++;
    slots[s].used = true;
    stack[depth++] = (Activation){caller, s};
    if (depth > nds_peak)
        nds_peak = depth;
    loading = false;
    return (uintptr_t)&code[s][e.offset] | 1;
}

uintptr_t nds_leave(void)
{
    if (loading || !depth)
        fail(9);
    Activation a = stack[--depth];
    if (a.slot >= SLOT_COUNT || !slots[a.slot].pins)
        fail(10);
    slots[a.slot].pins--;
    record(0x40000000u);
    return a.caller;
}
