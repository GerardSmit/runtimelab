// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The code overlay cache. The planner (planner.py) moves the bodies of selected
// managed methods into banks kept in storage. Calls reach them through resident
// gates, which load a bank into one of the interchangeable RAM slots on demand.
// See README.md and design.md. A console backend supplies storage access, the
// CPU gate, cache maintenance and the execution context checks through
// overlay-backend.h, found in eng/embedded/<os>/overlays.

#include <stdint.h>
#include <stdbool.h>
#include <string.h>
#include "overlay-backend.h"
#include "overlays.h"

typedef struct { uint32_t offset, size, checksum; } Bank;
#include "layout.h"

#if BANK_COUNT <= UINT16_MAX && MAX_DEPTH <= UINT16_MAX
typedef struct { uint16_t bank, pins; unsigned recent; } Slot;
#else
typedef struct { uint32_t bank, pins; unsigned recent; } Slot;
#endif

// The backend can place the gate path in fast memory for paged layouts.
#if PAGES_PER_SLOT > 1
#define GATE_CODE OVERLAY_GATE_CODE
#define GATE_DATA OVERLAY_GATE_DATA
#else
#define GATE_CODE
#define GATE_DATA
#endif

typedef struct
{
    uintptr_t caller;
    uint16_t slot;
#if RESTORE_ON_RETURN
    uint16_t pins;
#if BANK_COUNT <= UINT16_MAX && SLOT_BYTES <= 262140 && OVERLAY_WORD_CHECKSUM
    uint16_t suspended, overwritten;
#define EXTENT_UNIT 4u
#else
    unsigned suspended, overwritten;
#define EXTENT_UNIT 1u
#endif
#endif
} Activation;

// Patched by the packer after resident addresses have been resolved.
#ifndef OVERLAY_TEST
const volatile Bank overlay_directory[BANK_COUNT] = {{0x4b4e4142}};
#else
static Bank overlay_directory[BANK_COUNT];
#endif

static bool read_bank(Bank b, unsigned char* dest)
{
    return overlay_read(b.offset, b.size, dest);
}
static _Alignas(32) unsigned char code[SLOT_COUNT][SLOT_BYTES];
#ifndef SMALL_COUNT
#define SMALL_COUNT 0
#endif
#if SMALL_COUNT
static _Alignas(32) unsigned char smallCode[SMALL_COUNT * SMALL_BYTES];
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
        return smallCode + ((slot - SLOT_COUNT) / PAGES_PER_SLOT) * SMALL_BYTES +
               ((slot - SLOT_COUNT) % PAGES_PER_SLOT) * PAGE_BYTES;
#endif
    return code[slot];
}

#if MAX_DEPTH <= 128
static Activation stack[MAX_DEPTH] GATE_DATA;
#else
static Activation stack[MAX_DEPTH];
#endif
// Bounded by the 8-bit slot index. Only the CPU reads these records.
static Slot slots[TOTAL_SLOTS] GATE_DATA;
// One-based slot indices, zero means absent. Bound DTCM usage on large builds.
#if BANK_COUNT <= 1280
static uint8_t location[BANK_COUNT] GATE_DATA;
#else
static uint8_t location[BANK_COUNT];
#endif
_Static_assert(TOTAL_SLOTS <= UINT8_MAX, "overlay location overflow");
static unsigned depth GATE_DATA, clockTick GATE_DATA;
static bool loading GATE_DATA;
// Cumulative backend clock ticks. Install time includes the read and verification.
volatile unsigned overlay_install_ticks, overlay_read_ticks, overlay_verify_ticks;
volatile unsigned overlay_bytes, overlay_restore_bytes;
volatile unsigned overlay_loads, overlay_hits, overlay_peak, overlay_fault;
#if RESTORE_ON_RETURN
volatile unsigned overlay_restores;
#endif

#if OVERLAY_TRACE_ENTRIES
// Keep the first events in order. Never silently lose a prefix or accept
// a truncated trace as an exact replay. Bit 31 marks a miss, 30 a return.
volatile unsigned overlay_events[OVERLAY_TRACE_ENTRIES], overlay_count, overlay_dropped;
volatile unsigned overlay_layout;
static void record(unsigned event)
{
    overlay_layout = LAYOUT_ID;
    if (overlay_count < OVERLAY_TRACE_ENTRIES)
        overlay_events[overlay_count++] = event;
    else
        overlay_dropped = 1;
}
#else
#define record(event) ((void)0)
#endif

// The cache has a single owner thread, and it must not be entered from an
// interrupt or exception mode. The backend identifies both.
#ifndef OVERLAY_TEST
static OVERLAY_THREAD owner GATE_DATA;

static inline bool claim_context(void)
{
    OVERLAY_THREAD current = overlay_current_thread();
    if (!overlay_thread_mode() || (owner && owner != current))
        return false;
    owner = current;
    return true;
}

static inline bool owns_context(void)
{
    return overlay_thread_mode() && owner == overlay_current_thread();
}
#else
#define claim_context() true
#define owns_context() true
#endif

#if OVERLAY_LITERAL_BYTES
#include <stdlib.h>

// Frozen strings contain no managed references. Their backing storage never
// moves. Keep the sync word immediately before the object and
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
volatile unsigned overlay_literal_count, overlay_literal_bytes;

// Cache the sectors covering recently requested literals, including the
// often shared header and text sector. The final sector may be partial.
enum
{
    SECTOR_BYTES = OVERLAY_SECTOR_BYTES,
    LITERAL_PAGES = OVERLAY_LITERAL_BYTES < OVERLAY_LITERAL_PAGES * OVERLAY_SECTOR_BYTES ? 1 : OVERLAY_LITERAL_PAGES,
};
static _Alignas(32) unsigned char literal_pages[LITERAL_PAGES][SECTOR_BYTES];
static uint32_t literal_tags[LITERAL_PAGES];

static bool literal_read(unsigned offset, unsigned bytes, void* dest)
{
    if (offset > OVERLAY_LITERAL_BYTES || bytes > OVERLAY_LITERAL_BYTES - offset)
        return false;
    unsigned char* text = dest;
    while (bytes)
    {
        unsigned base = offset - offset % SECTOR_BYTES;
        unsigned index = (base / SECTOR_BYTES) % LITERAL_PAGES;
        unsigned char* page = literal_pages[index];
        unsigned available = OVERLAY_LITERAL_BYTES - base;
        if (available > sizeof(literal_pages[0]))
            available = sizeof(literal_pages[0]);
        if (literal_tags[index] != base + 1)
        {
            literal_tags[index] = 0;
            if (!read_bank((Bank){base, available, 0}, page))
                return false;
            literal_tags[index] = base + 1;
        }
        unsigned n = available - (offset - base);
        if (n > bytes)
            n = bytes;
        memcpy(text, page + (offset - base), n);
        offset += n;
        text += n;
        bytes -= n;
    }
    return true;
}

// Lifetime matches the frozen segment. Amortize small allocations without
// moving any published object or giving long strings their own unused slab.
static Literal* reserve_literal(unsigned bytes)
{
    static unsigned char* next;
    static unsigned left;
    const unsigned align = _Alignof(Literal);
    unsigned rounded = (bytes + align - 1) & ~(align - 1);
    if (rounded > left)
    {
        if (rounded > OVERLAY_LITERAL_SLAB / 4 || OVERLAY_LITERAL_BYTES < OVERLAY_LITERAL_SLAB)
            return malloc(bytes);
        unsigned char* block = malloc(OVERLAY_LITERAL_SLAB);
        if (!block)
            return malloc(bytes);
        next = block;
        left = OVERLAY_LITERAL_SLAB;
    }
    Literal* value = (Literal*)next;
    next += rounded;
    left -= rounded;
    return value;
}

void* overlay_literal(uintptr_t token)
{
    if (OVERLAY_RESIDENT_ADDRESS(token))
        return (void*)token; // Also referenced from resident data.
    if (!claim_context())
        overlay_fail(4);
    if (loading || token < 4 || (token & 3) || token > OVERLAY_LITERAL_BYTES - 8)
        overlay_fail(13);
    Literal** bucket = &literals[(token >> 2) % 128];
    for (Literal* p = *bucket; p; p = p->next)
        if (p->token == token)
            return &p->type;
    loading = true;
    uint32_t header[2];
    if (!literal_read(token, 8, header) ||
        header[0] >= (OVERLAY_LITERAL_BYTES - token - 8) / 2)
        overlay_fail(13);
    unsigned bytes = (header[0] + 1) * 2;
    Literal* p = reserve_literal(sizeof(Literal) + bytes);
    if (!p)
        overlay_fail(14);
    unsigned char* text = (unsigned char*)p->chars;
    if (!literal_read(token + 8, bytes, text))
        overlay_fail(2);
    uint32_t hash = 2166136261u;
    for (unsigned i = 0; i < bytes; i++)
        hash = (hash ^ text[i]) * 16777619u;
    if (hash != header[1] || p->chars[header[0]])
        overlay_fail(3);
    p->token = token;
    p->sync = 0;
    p->type = &__MethodTable_String;
    p->length = header[0];
    p->next = *bucket;
    *bucket = p;
    overlay_literal_count++;
    overlay_literal_bytes += sizeof(Literal) + bytes;
    loading = false;
    return &p->type;
}
#endif

#if PAGES_PER_SLOT > 1
// A bank occupies adjacent pages. Only the first page owns a mapping.
// Use the full small arena for pages. At saturation the same full-size
// slot can suspend callers of either size, so a spill never overwrites
// an adjacent pinned bank.
static uint8_t extraPages[TOTAL_SLOTS] GATE_DATA;

static inline unsigned page_count(unsigned size)
{
    unsigned count = (size + PAGE_BYTES - 1) / PAGE_BYTES;
    // Rounding page boundaries down leaves padding in each last page.
    // Any complete run of PAGES_PER_SLOT includes exactly one such tail.
    return size <= SMALL_BYTES && count > PAGES_PER_SLOT ? PAGES_PER_SLOT : count;
}

// A zero retention window permits demand loading of cold or recent banks.
// Speculation must leave recent banks and all live callers alone.
static GATE_CODE unsigned select_pages(unsigned size, unsigned best, unsigned retain)
{
    unsigned oldest = best == TOTAL_SLOTS ? 0 : clockTick - slots[best].recent;
    unsigned need = page_count(size);
    unsigned first = SLOT_COUNT;

    // Only try starts at bank boundaries. Replacing a bank from its
    // middle would leave a stale owner and invalidate its cached gates.
    for (unsigned start = first; start + need <= TOTAL_SLOTS; )
    {
        unsigned youngest = UINT32_MAX;
        bool available = true;
        unsigned next = start + 1 + extraPages[start];
        for (unsigned i = start; i < start + need; i += 1 + extraPages[i])
        {
            if (slots[i].pins || (slots[i].bank && clockTick - slots[i].recent < retain))
            {
                next = i + 1 + extraPages[i];
                available = false;
                break;
            }
            if (!slots[i].bank)
                continue;
            unsigned age = clockTick - slots[i].recent;
            // Keep the refill bias bounded so even large dead banks age out.
            unsigned bytes = (1 + extraPages[i]) * PAGE_BYTES;
            if (bytes < SMALL_BYTES && age < UINT32_MAX - SMALL_BYTES)
                age += (SMALL_BYTES - bytes) >> 4;
            if (age < youngest)
                youngest = age;
            if (youngest <= oldest && best != TOTAL_SLOTS)
                break;
        }
        if (available && (best == TOTAL_SLOTS || youngest > oldest))
        {
            best = start;
            oldest = youngest;
            if (oldest == UINT32_MAX)
                return best;
        }
        start = next;
    }
    return best;
}

static inline unsigned page_victim(unsigned size)
{
    unsigned s = select_pages(size, TOTAL_SLOTS, 0);
    if (s != TOTAL_SLOTS)
        return s;
    // A paged layout requires restoration and prohibits locked banks.
    for (unsigned i = 0; i < SLOT_COUNT; i++)
        if (!slots[i].pins)
            return i;
    return 0;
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
#if PAGES_PER_SLOT > 1
    // Do not cycle two fixed slots while cold pages are available. An
    // oversized method can share the arena with active large callers.
    best = select_pages(size, best, 0);
#endif
    if (best != TOTAL_SLOTS)
        return best;
#if RESTORE_ON_RETURN
    // At saturation every unlocked slot has live callers. Use the same
    // lane until the nested chain unwinds. Other pinned slots stay intact.
    for (unsigned s = begin; s < begin + count; s++)
        if (!IS_LOCKED(slots[s].bank - 1))
            return s;
#endif
    overlay_fail(1);
}

static bool try_install(unsigned s, unsigned id, Bank b, unsigned bytes, bool speculative)
{
    loading = true;
    if (!bytes || bytes > b.size || b.size > SLOT_BYTES || location[id] || s >= TOTAL_SLOTS)
        overlay_fail(12);
#if SMALL_COUNT
#if PAGES_PER_SLOT > 1
    if (s >= SLOT_COUNT)
    {
        unsigned count = page_count(b.size);
        if (s + count > TOTAL_SLOTS)
            overlay_fail(12);
        for (unsigned i = s; i < s + count; )
        {
            if (slots[i].pins)
                overlay_fail(12);
            unsigned next = i + 1 + extraPages[i];
            if (slots[i].bank)
                location[slots[i].bank - 1] = 0;
            slots[i].bank = 0;
            extraPages[i] = 0;
            i = next;
        }
        extraPages[s] = count - 1;
    }
#else
    if ((s >= SLOT_COUNT) != (b.size <= SMALL_BYTES))
        overlay_fail(12);
#endif
#endif
    if (slots[s].bank)
        location[slots[s].bank - 1] = 0;
    slots[s].bank = 0;
    unsigned char* dest = address(s);
    // A suspended bank's untouched suffix remains in the same slot. Read
    // only the overwritten prefix, but verify the entire restored bank.
    unsigned started = OVERLAY_CLOCK();
    Bank transfer = b;
    transfer.size = bytes;
    if (!read_bank(transfer, dest))
    {
        if (speculative)
            goto discard;
        overlay_fail(2);
    }
    unsigned loaded = OVERLAY_CLOCK();
    overlay_read_ticks += loaded - started;
    overlay_bytes += bytes;
    uint32_t hash = 2166136261u;
    unsigned i = 0;
#if OVERLAY_WORD_CHECKSUM
    // Bank code and entry offsets are both little-endian, word aligned.
    if (b.size & 3)
        overlay_fail(12);
    const uint32_t prime = 16777619u;
    for (; b.size - i >= 16; i += 16)
    {
        uint32_t words[4];
        memcpy(words, __builtin_assume_aligned(dest + i, 4), sizeof(words));
        hash = (hash ^ words[0]) * prime;
        hash = (hash ^ words[1]) * prime;
        hash = (hash ^ words[2]) * prime;
        hash = (hash ^ words[3]) * prime;
    }
    for (; i < b.size; i += 4)
    {
        uint32_t word;
        memcpy(&word, __builtin_assume_aligned(dest + i, 4), sizeof(word));
        hash = (hash ^ word) * 16777619u;
    }
#else
    // A size-optimized build otherwise branches for every byte.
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
    {
        if (speculative)
            goto discard;
        overlay_fail(3);
    }
    overlay_verify_ticks += OVERLAY_CLOCK() - loaded;
    overlay_sync_code(dest, (bytes + 31u) & ~31u);
    slots[s].bank = id + 1;
    location[id] = s + 1;
    overlay_loads++;
    overlay_install_ticks += OVERLAY_CLOCK() - started;
    return true;

discard:
    // A speculative failure leaves no executable mapping. A later real
    // call retries the I/O and performs all normal integrity checks.
#if PAGES_PER_SLOT > 1
    extraPages[s] = 0;
#endif
    loading = false;
    return false;
}

static void install(unsigned s, unsigned id, Bank b, unsigned bytes)
{
    try_install(s, id, b, bytes, false);
}

void overlay_preload(void)
{
    if (depth || loading)
        overlay_fail(11);
    for (unsigned id = 0; id < BANK_COUNT; id++)
    {
        if (!IS_LOCKED(id) || location[id])
            continue;
        Bank b = overlay_directory[id];
        if (!b.size || b.size > SLOT_BYTES)
            overlay_fail(7);
        unsigned s = victim(b.size);
        if (slots[s].pins)
            overlay_fail(11);
        install(s, id, b, b.size);
        loading = false;
    }
}

#if PREFETCH_COUNT
// Read only the small table of phase anchors at a frame boundary. No
// additional per-call profiling is needed. A hit on an anchor in the
// current frame is the only signal that permits new speculative reads.
volatile unsigned overlay_prefetched, overlay_prefetch_bytes;
static unsigned previousTick, olderTick, phase, cursor, scanned;

// Some loops touch their movement or animation code just once per step.
// Keep seven frame boundaries, without adding work to the call gate.
// On a phase change only the two most recent frames carry over.
static unsigned active_age(unsigned next, unsigned active)
{
    enum { Frames = 7 };
    static unsigned boundary[Frames];
    if (next != phase)
        for (unsigned i = 0; i < Frames; i++)
            boundary[i] = clockTick - active;
    unsigned age = clockTick - boundary[0];
    for (unsigned i = 1; i < Frames; i++)
        boundary[i - 1] = boundary[i];
    boundary[Frames - 1] = clockTick;
    return age > active ? age : active;
}

// A few isolated hot pages can separate free runs. Only between frames,
// move up to two single-page banks into cold holes instead of re-reading
// a multi-page bank on demand. The caller requires an empty gate stack.
// Cached targets validate the slot owner, so moving a bank also invalidates
// the old address without a scan of the gate cache.
static unsigned make_run(unsigned size, unsigned retain)
{
    enum { Limit = 2 };
    unsigned first = SLOT_COUNT;
    unsigned need = page_count(size);
    if (need <= 1 || need > TOTAL_SLOTS - first)
        return TOTAL_SLOTS;
    unsigned from[Limit], to[Limit];
    for (unsigned start = first; start + need <= TOTAL_SLOTS; )
    {
        unsigned count = 0, end = start + need;
        unsigned next = start + 1 + extraPages[start];
        unsigned i = start;
        for (; i < end; i += 1 + extraPages[i])
        {
            if (slots[i].pins)
                break;
            if (slots[i].bank && clockTick - slots[i].recent < retain)
            {
                if (extraPages[i] || count == Limit)
                    break;
                from[count++] = i;
            }
        }
        if (i < end)
        {
            start = slots[i].pins || extraPages[i] ? i + 1 + extraPages[i] : next;
            continue;
        }

        unsigned found = 0;
        for (i = first; i < TOTAL_SLOTS && found < count; i += 1 + extraPages[i])
        {
            if (i >= start && i < end)
                continue;
            if (!extraPages[i] && !slots[i].pins &&
                (!slots[i].bank || clockTick - slots[i].recent >= retain))
                to[found++] = i;
        }
        if (found != count)
            return TOTAL_SLOTS;
        for (unsigned j = 0; j < count; j++)
        {
            unsigned src = from[j], dst = to[j];
            if (slots[dst].bank)
                location[slots[dst].bank - 1] = 0;
            unsigned char* dest = address(dst);
            memcpy(dest, address(src), PAGE_BYTES);
            overlay_sync_code(dest, PAGE_BYTES);
            slots[dst] = slots[src];
            slots[src].bank = 0;
            location[slots[dst].bank - 1] = dst + 1;
        }
        return start;
    }
    return TOTAL_SLOTS;
}

// The host supplies the remaining work budget in backend clock ticks. Only the
// owning application thread may run this hook, outside any managed gate.
void overlay_prefetch(unsigned budget)
{
    if (!owns_context())
        return;
    if (loading || depth)
        return;

    unsigned started = OVERLAY_CLOCK();
    unsigned active = clockTick - olderTick;
    unsigned newest = clockTick - previousTick;
    olderTick = previousTick;
    previousTick = clockTick;
    unsigned next = 0;
    for (unsigned i = 0; i < PREFETCH_COUNT; i++)
    {
        unsigned loc = location[prefetch_rules[i][0]];
        if (!loc)
            continue;
        unsigned age = clockTick - slots[loc - 1].recent;
        if (age < newest)
        {
            next = i + 1;
            newest = age;
        }
    }
    if (!next)
    {
        phase = 0;
        return;
    }
    active = active_age(next, active);
    unsigned begin = prefetch_rules[next - 1][1];
    unsigned end = prefetch_rules[next - 1][2];
    // Demand loads can evict part of a plan that was already visited.
    // Revisit it in priority order, without rescanning a completed phase
    // on every idle frame.
    if (next != phase || scanned != overlay_loads)
    {
        phase = next;
        cursor = begin;
        scanned = overlay_loads;
    }
    else if (cursor == end)
        return;

    // Keep the higher-priority prefix through the current batch. A timestamp
    // at this boundary cannot count as a new phase hit in the following frame.
    for (unsigned j = begin; j < cursor; j++)
    {
        unsigned loc = location[prefetch_banks[j]];
        if (loc)
            slots[loc - 1].recent = clockTick;
    }
    while (cursor < end)
    {
        unsigned id = prefetch_banks[cursor];
        if (location[id])
        {
            slots[location[id] - 1].recent = clockTick;
            cursor++;
            continue;
        }
        Bank b = overlay_directory[id];
        if (!b.size || b.size > SLOT_BYTES)
            return;
        // Allow for selection, card startup and verification. Recheck
        // elapsed time after every read, including the checksum and flush.
        unsigned elapsed = OVERLAY_CLOCK() - started;
        if (elapsed >= budget || OVERLAY_READ_COST(b.size) > budget - elapsed)
            return;
        unsigned s = TOTAL_SLOTS;
        if (b.size > SMALL_BYTES)
        {
            for (unsigned j = 0; j < SLOT_COUNT; j++)
            {
                if (!slots[j].bank)
                {
                    s = j;
                    break;
                }
                if (!slots[j].pins && clockTick - slots[j].recent >= active &&
                    (s == TOTAL_SLOTS || clockTick - slots[j].recent > clockTick - slots[s].recent))
                    s = j;
            }
        }
        if (s == TOTAL_SLOTS)
            s = select_pages(b.size, TOTAL_SLOTS, active);
        if (s == TOTAL_SLOTS && budget - elapsed > OVERLAY_COMPACT_COST(b.size))
            s = make_run(b.size, active);
        cursor++;
        if (s == TOTAL_SLOTS)
            continue;
        if (!try_install(s, id, b, b.size, true))
            return;
        slots[s].recent = clockTick;
        loading = false;
        scanned = overlay_loads;
        overlay_prefetched++;
        overlay_prefetch_bytes += b.size;
    }
}
#else
void overlay_prefetch(unsigned budget)
{
    (void)budget;
}
#endif

// Prefetch with the console's default budget (OVERLAY_PREFETCH_BUDGET).
void overlay_prefetch_default(void)
{
    overlay_prefetch(OVERLAY_PREFETCH_BUDGET);
}

// A gate target is immutable for a given bank and slot. Cache the
// resolved address, but check the current slot owner on every hit. A
// replacement (including a whole-bank spill over small pages) must go
// through the ordinary loader and checksum path before reuse.
#if PAGES_PER_SLOT > 1 && ENTRY_COUNT <= UINT16_MAX && BANK_COUNT <= UINT16_MAX
#define OVERLAY_GATE_CACHE 1
// XOR is reversible given the upper byte, so the low byte of
// the index is implicit in the cache address.
typedef struct { uintptr_t target; uint16_t bank; uint8_t slot, tag; } GateTarget;
static GateTarget targets[256] GATE_DATA;
#endif

static __attribute__((noinline)) GATE_CODE uintptr_t resolve(unsigned index, uintptr_t caller)
{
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
        overlay_fail(6);
    Bank b = overlay_directory[id];
    unsigned count = first[id+1] - first[id];
    if (b.size > SLOT_BYTES || count >= b.size / 4u)
        overlay_fail(7);
    unsigned s;
    Activation frame = {.caller = caller};
    record(index | (location[id] ? 0u : 0x80000000u));
    if (location[id])
    {
        s = location[id] - 1;
        if (s >= TOTAL_SLOTS || slots[s].bank != id + 1u)
            overlay_fail(8);
        overlay_hits++;
    }
    else
    {
        s = victim(b.size);
#if RESTORE_ON_RETURN
        if (slots[s].pins)
        {
            frame.suspended = slots[s].bank;
            frame.pins = slots[s].pins;
            frame.overwritten = b.size / EXTENT_UNIT;
            slots[s].pins = 0;
        }
#endif
        install(s, id, b, b.size);
    }
    unsigned limit = b.size - 4u * count;
    uint32_t offset;
    memcpy(&offset, address(s) + limit + 4u * (index - first[id]), sizeof(offset));
    if ((offset & 3) || offset >= limit)
        overlay_fail(7);
    slots[s].pins++;
    slots[s].recent = ++clockTick;
    frame.slot = s;
    stack[depth++] = frame;
    if (depth > overlay_peak)
        overlay_peak = depth;
    loading = false;
    uintptr_t target = OVERLAY_CODE_POINTER(address(s) + offset);
#ifdef OVERLAY_GATE_CACHE
    targets[(index ^ (index >> 8)) & 255] = (GateTarget){target, id + 1, s, index >> 8};
#endif
    return target;
}

GATE_CODE uintptr_t overlay_enter(unsigned index, uintptr_t caller)
{
    if (!claim_context())
        overlay_fail(4);
    if (loading || depth >= MAX_DEPTH || index >= ENTRY_COUNT)
        overlay_fail(5);
#ifdef OVERLAY_GATE_CACHE
    GateTarget* cached = &targets[(index ^ (index >> 8)) & 255];
    if (cached->bank && cached->tag == (index >> 8) && slots[cached->slot].bank == cached->bank)
    {
        unsigned slot = cached->slot;
        slots[slot].pins++;
        slots[slot].recent = ++clockTick;
        stack[depth++] = (Activation){.caller = caller, .slot = slot};
        if (depth > overlay_peak)
            overlay_peak = depth;
        overlay_hits++;
        record(index);
        return cached->target;
    }
#endif
    return resolve(index, caller);
}

#if RESTORE_ON_RETURN
static __attribute__((noinline)) void resume_caller(Activation a)
{
    unsigned id = a.suspended - 1;
    if (slots[a.slot].pins || id >= BANK_COUNT || !a.pins)
        overlay_fail(13);
    // A deeper call may have written past its immediate caller's end.
    // Carry the largest extent up the chain for this slot, even across
    // intervening hits and calls using other slots.
    for (unsigned i = depth; i; i--)
    {
        Activation* outer = &stack[i - 1];
        if (outer->slot == a.slot && outer->suspended)
        {
            if (outer->overwritten < a.overwritten)
                outer->overwritten = a.overwritten;
            break;
        }
    }
    Bank b = overlay_directory[id];
    unsigned overwritten = a.overwritten * EXTENT_UNIT;
    unsigned bytes = overwritten < b.size ? overwritten : b.size;
#if PAGES_PER_SLOT > 1
    // A recursive call can reload a suspended bank in a smaller gap.
    // The outer caller must resume at its original address. All calls to
    // the temporary copy have returned by now, so discard that mapping.
    if (location[id])
    {
        unsigned other = location[id] - 1;
        if (other >= TOTAL_SLOTS || slots[other].bank != id + 1 || slots[other].pins)
            overlay_fail(13);
        slots[other].bank = 0;
        extraPages[other] = 0;
        location[id] = 0;
    }
#endif
    install(a.slot, id, b, bytes);
    overlay_restore_bytes += bytes;
    slots[a.slot].pins = a.pins;
    slots[a.slot].recent = ++clockTick;
    overlay_restores++;
    loading = false;
}
#endif

GATE_CODE uintptr_t overlay_leave(void)
{
    if (loading || !depth)
        overlay_fail(9);
    Activation a = stack[--depth];
    if (a.slot >= TOTAL_SLOTS || !slots[a.slot].pins)
        overlay_fail(10);
    slots[a.slot].pins--;
#if RESTORE_ON_RETURN
    if (a.suspended)
        resume_caller(a);
#endif
    record(0x40000000u);
    return a.caller;
}
