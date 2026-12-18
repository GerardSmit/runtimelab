// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __EMBEDDEDPLATFORM_H__
#define __EMBEDDEDPLATFORM_H__

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

// The part of the embedded platforms' OS layer that differs per embedded platform. Each embedded platform implements
// all of it in gc/embedded/<os>/, which the build picks by CLR_CMAKE_TARGET_OS, and an embedded platform that misses a
// function fails to link. The GC (gcenv.embedded.cpp, embeddedwindow.cpp), the runtime's PAL (PalUnix.cpp,
// Runtime/embedded) and System.Native (pal_embedded.c) all build on it.
#ifdef __cplusplus
extern "C"
{
#endif

// The memory window (see embeddedwindow.cpp).

// Finds or allocates the window at startup: its first address, page aligned, and its size in pages.
bool EmbeddedPlatformInitializeWindow(uintptr_t* base, size_t* pageCount);

// Maps (commits) or unmaps (decommits) pages of the window. An embedded platform that backs the whole window when it
// allocates it (a "flat" window) has nothing to do here. The caller zeroes the pages that it commits.
bool EmbeddedPlatformMapPages(uintptr_t address, size_t size, bool map);

// The memory that the process can commit, and how much of it is in use. Embedded platforms with a flat window report
// the window, see EmbeddedGetWindowCommitValues.
void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used);

// Threads.

// Sleeps for at least the given time.
void EmbeddedPlatformSleep(uint32_t milliseconds);

// Gives up the processor so that every other ready thread can run, also one of a lower priority. The embedded platforms
// schedule strictly by priority, and a thread that waits for a lock owned by a lower priority thread would
// otherwise spin forever. A zero sleep or sched_yield only lets threads of the same priority run, so this
// usually sleeps for about 1 ms.
void EmbeddedPlatformYield(void);

// The number of processors that run managed code, and the one that the current thread runs on.
uint32_t EmbeddedPlatformProcessorCount(void);
uint32_t EmbeddedPlatformCurrentProcessor(void);

// The process.

uint32_t EmbeddedPlatformProcessId(void);

// Stops in the debugger, or ends the process.
void EmbeddedPlatformDebugBreak(void);

// Writes a message where a developer can read it (the debugger or the system log), besides standard error,
// which goes nowhere on most embedded platforms.
void EmbeddedPlatformDebugOutput(const char* message, size_t length);

// The size of the largest cache of a processor, which sizes the first generation of the GC.
size_t EmbeddedPlatformCacheSize(void);

// Helpers for the implementations.

// Commit values for a flat window: the window is all the memory the runtime can use, and its committed pages are
// in use.
void EmbeddedGetWindowCommitValues(uint64_t* limit, uint64_t* used);

// The size of a flat window: _nativeaot_memory_size if the host defines it (like newlib's
// _newlib_heap_size_user), or else the given default. Round up to a page on DS and 32 pages elsewhere.
size_t EmbeddedGetFlatWindowSize(size_t defaultSize);

#ifdef __cplusplus
}
#endif

#endif // __EMBEDDEDPLATFORM_H__
