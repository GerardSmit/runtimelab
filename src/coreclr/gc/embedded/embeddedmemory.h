// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __EMBEDDEDMEMORY_H__
#define __EMBEDDEDMEMORY_H__

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

// The memory window that the GC, the PAL and System.Native share on the embedded platforms, see embeddedwindow.cpp.
// Callers must not use memory that is reserved but not committed: on Horizon it is not mapped, and elsewhere it
// may stay accessible, so a use does not fault. Committed memory is zero.
#ifdef __cplusplus
extern "C"
{
#endif

// Called once by the GC's initialization, before any other function here.
bool EmbeddedInitializeWindow(void);
size_t EmbeddedGetWindowSize(void);
uintptr_t EmbeddedGetWindowEnd(void);

void* EmbeddedReserveMemory(size_t size, size_t alignment);
bool EmbeddedReleaseMemory(void* address, size_t size);
bool EmbeddedCommitMemory(void* address, size_t size);
bool EmbeddedDecommitMemory(void* address, size_t size);

#ifdef __cplusplus
}
#endif

#endif // __EMBEDDEDMEMORY_H__
