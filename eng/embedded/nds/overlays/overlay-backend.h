// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The Nintendo DS (ARM9) backend of the code overlay cache (eng/embedded/overlays/overlays.h):
// Thumb bodies entered through gate.S, banks read from NitroFS by storage.c, Calico threads
// and the ARM946E-S caches. Included by overlays.c only.

#pragma once

#include <nds.h>
#include <calico/arm/cache.h>
#include <calico/system/thread.h>
#include <calico/system/tick.h>

#define OVERLAY_CLOCK() ((unsigned)tickGetCount())

// Gate entry and return in ITCM and the target cache in DTCM.
#define OVERLAY_GATE_CODE __attribute__((section(".itcm.overlay")))
#define OVERLAY_GATE_DATA __attribute__((section(".sbss.overlay")))

#define OVERLAY_THREAD Thread*
static inline Thread* overlay_current_thread(void)
{
    return threadGetSelf();
}

// System or user mode, not an interrupt or exception handler.
static inline bool overlay_thread_mode(void)
{
    unsigned mode;
    __asm__ volatile ("mrs %0, cpsr" : "=r"(mode));
    return (mode & 31) == 31 || (mode & 31) == 16;
}

static inline void overlay_sync_code(void* code, unsigned bytes)
{
    armDCacheFlush(code, bytes);
    armICacheInvalidate(code, bytes);
}

// Bodies are Thumb code.
#define OVERLAY_CODE_POINTER(code) ((uintptr_t)(code) | 1)

// Main RAM below the ARM7 area holds the resident frozen objects.
#define OVERLAY_RESIDENT_ADDRESS(address) ((address) >= 0x02000000 && (address) < 0x02380000)

// A cartridge transfers 512-byte sectors.
#define OVERLAY_SECTOR_BYTES 512

// Card startup, selection and verification, in Calico ticks (TICK_FREQ, about 524 kHz).
#define OVERLAY_READ_COST(bytes) (180 + (bytes) / 7)
#define OVERLAY_COMPACT_COST(bytes) (600 + (bytes) / 7)

// About a quarter of a 60 Hz frame.
#ifndef OVERLAY_PREFETCH_BUDGET
#define OVERLAY_PREFETCH_BUDGET 2048
#endif
