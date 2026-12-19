// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __EMBEDDEDTHREAD_H__
#define __EMBEDDEDTHREAD_H__

#include <pthread.h>
#include <stddef.h>

// Threading settings that the runtime (PalUnix.cpp) and System.Native (pal_embedded.c) share on the embedded platforms.

// The stack size of the threads that the runtime and System.Native create when no size is given. The default
// stack of the embedded platforms' pthreads (32 KB on newlib) is too small for the GC and for managed code.
#ifdef TARGET_NDS
// Native and shadow stacks both consume main memory on the 4 MiB DS.
#define EMBEDDED_DEFAULT_STACK_SIZE (32 * 1024)
#else
#define EMBEDDED_DEFAULT_STACK_SIZE (256 * 1024)
#endif

// The stacks of those threads are a multiple of this size. Some of the embedded platforms' pthreads only take sizes that
// are a multiple of 8 bytes, and libnx only takes whole pages. A toolchain file can raise it.
#ifndef EMBEDDED_STACK_SIZE_GRANULARITY
#define EMBEDDED_STACK_SIZE_GRANULARITY 16
#endif

#ifdef __cplusplus
extern "C"
{
#endif

// Called first on a thread that the runtime or System.Native created, with the size of the stack that it asked
// for. An embedded platform that cannot ask its system for the bounds of a stack (PalEmbeddedGetStackBounds) records
// the size here, since only the creator of the thread knows it. Optional per embedded platform: PalEmbedded.cpp has an
// empty default for the embedded platforms whose system knows the stacks of its threads.
void PalEmbeddedThreadStarted(size_t stackSize);

// Called on the creating thread with each thread that the runtime or System.Native created, once pthread_create has
// returned. Those threads are created detached. An embedded platform whose pthread_create ignores the detach state of
// the attributes detaches them here. Optional per embedded platform: PalEmbedded.cpp has an empty default.
void PalEmbeddedThreadCreated(pthread_t thread);

// TODO-LLVM: detaches threads from a start trampoline because the C library never runs thread-local destructors; remove
//   once the PAL has a thread-exit notification that does not need them. See issue #429.
// Detaches the current thread from the runtime, if it was attached. The embedded platforms do not run the destructors
// of thread locals, which detach a thread on other Unix systems, so System.Native calls this when the start routine
// of a thread that it created returns.
void PalEmbeddedDetachCurrentThread(void);

#ifdef __cplusplus
}
#endif

#endif // __EMBEDDEDTHREAD_H__
