// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __PALEMBEDDED_H__
#define __PALEMBEDDED_H__

// The runtime's PAL on the embedded platforms. PalUnix.cpp calls these hooks where the embedded platforms differ from
// Unix. The shared part is in PalEmbedded.cpp, and each embedded platform implements the rest in embedded/<os> (next to
// the GC's platform layer in gc/embedded/<os>, see embeddedplatform.h).

#include "embeddedmemory.h"
#include "embeddedplatform.h"
#include "embeddedthread.h"

// Per embedded platform.

// Checks that the current thread can run managed code, when it attaches to the runtime, and fails fast if not.
void PalEmbeddedAttachThread();

// Releases what the embedded platform keeps for the current thread, after it was detached from the runtime: its
// thread-locals, if the embedded platform emulates them, or its claim on the FPU. Called when the start routine of a
// thread that the runtime or System.Native created returns (PalEmbeddedDetachCurrentThread). Optional: PalEmbedded.cpp
// has an empty default for the embedded platforms that keep nothing per thread.
void PalEmbeddedThreadExit();

// The bounds of the current thread's native stack. An embedded platform that cannot ask its system for them can use the
// size that PalEmbeddedThreadStarted (embeddedthread.h) recorded.
bool PalEmbeddedGetStackBounds(void** stackLow, void** stackHigh);

// Shared.

// The name of the module of the runtime: the embedded platforms link a single static image.
int32_t PalEmbeddedGetModuleFileName(const char** moduleName);

#endif // __PALEMBEDDED_H__
