// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A host backend for the native cache test (cache.c), which implements the storage
// functions itself.

#pragma once

#define OVERLAY_TEST
#define OVERLAY_BACKEND_LINKAGE static
#define OVERLAY_CLOCK() 0u
#define OVERLAY_GATE_CODE
#define OVERLAY_GATE_DATA
#define OVERLAY_THREAD int
#define OVERLAY_CODE_POINTER(code) ((uintptr_t)(code) | 1)
#define OVERLAY_RESIDENT_ADDRESS(address) ((address) >= 0x02000000 && (address) < 0x02380000)
#define OVERLAY_SECTOR_BYTES 512
#define OVERLAY_READ_COST(bytes) (180 + (bytes) / 7)
#define OVERLAY_COMPACT_COST(bytes) (600 + (bytes) / 7)

static inline void overlay_sync_code(void* code, unsigned bytes)
{
    (void)code;
    (void)bytes;
}
