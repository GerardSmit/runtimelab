// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The process-wide memory barrier of the embedded platforms where all managed code runs on one core: that core sees its
// own accesses in order, and another thread can only observe them after a context switch, so ordering them here is
// enough. An embedded platform that runs managed code on several cores has its own barrier.c.

#include "minipalembedded.h"

bool minipal_embedded_initialize_memory_barrier(void)
{
    return true;
}

void minipal_embedded_memory_barrier(void)
{
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
}
