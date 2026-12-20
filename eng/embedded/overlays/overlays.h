// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The interface of the code overlay cache (overlays.c), for the host program and
// for the console backend in eng/embedded/<os>/overlays.

#pragma once

#include <stdbool.h>
#include <stdint.h>

// Host API. Call these on the thread that runs managed code, outside any
// managed call.

// Load the banks that the rules mark as preloaded, once at startup.
void overlay_preload(void);
// Speculatively load banks for the next phase within the given number of
// backend clock ticks. Call it once per frame with the time left in the frame.
void overlay_prefetch(unsigned budget);
// overlay_prefetch with the console's default budget (OVERLAY_PREFETCH_BUDGET).
void overlay_prefetch_default(void);

// Counters for profiling and the debugger.
extern volatile unsigned overlay_loads, overlay_hits, overlay_peak, overlay_fault;
extern volatile unsigned overlay_install_ticks, overlay_read_ticks, overlay_verify_ticks;
extern volatile unsigned overlay_bytes, overlay_restore_bytes;

// Called by the gate (the backend's CPU-specific entry stub) and by managed code.
uintptr_t overlay_enter(unsigned index, uintptr_t caller);
uintptr_t overlay_leave(void);
void* overlay_literal(uintptr_t token);

// Backend contract. overlay-backend.h, included before this header, defines:
//   OVERLAY_CLOCK()                 a free-running tick counter for profiling and the prefetch budget
//   OVERLAY_GATE_CODE, _DATA        section attributes for the gate path of paged layouts
//   OVERLAY_THREAD                  the type of a thread handle
//   overlay_current_thread()        the current thread handle
//   overlay_thread_mode()           whether the CPU runs a thread, not an interrupt or exception handler
//   overlay_sync_code(p, n)         make n bytes of newly written code at p visible to instruction fetch
//   OVERLAY_CODE_POINTER(p)         the call target for a body loaded at p (for example the Thumb bit)
//   OVERLAY_RESIDENT_ADDRESS(a)     whether a literal token is the address of a resident object
//   OVERLAY_SECTOR_BYTES            the storage transfer unit that bank and literal reads align to
//   OVERLAY_READ_COST(bytes)        estimated ticks to read and verify a bank, for the prefetch budget
//   OVERLAY_COMPACT_COST(bytes)     estimated ticks before moving pages to make room for a prefetch
// and may override the per-console settings below. The backend also implements:
#ifndef OVERLAY_BACKEND_LINKAGE
#define OVERLAY_BACKEND_LINKAGE
#endif
// Read size bytes at offset of the bank file in storage.
OVERLAY_BACKEND_LINKAGE bool overlay_read(uint32_t offset, uint32_t size, void* dest);
// Stop after an unrecoverable error. The reason is stored in overlay_fault.
OVERLAY_BACKEND_LINKAGE _Noreturn void overlay_fail(unsigned reason);

// Per-console settings. A console sets its defaults in overlay-backend.h, and
// a build can override them with -D.
#ifndef OVERLAY_PREFETCH_BUDGET
// The budget of overlay_prefetch_default, in backend clock ticks.
#define OVERLAY_PREFETCH_BUDGET 0
#endif
#ifndef OVERLAY_LITERAL_PAGES
// Storage sectors of literal records kept in RAM.
#define OVERLAY_LITERAL_PAGES 8
#endif
#ifndef OVERLAY_LITERAL_SLAB
// Bytes per allocation block shared by short literals.
#define OVERLAY_LITERAL_SLAB 2048
#endif
#ifndef OVERLAY_TRACE_ENTRIES
// Entries in the call trace for profiling, 0 to disable it.
#define OVERLAY_TRACE_ENTRIES 0
#endif
