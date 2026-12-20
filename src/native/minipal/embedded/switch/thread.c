// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <switch/types.h>
#include <switch/kernel/svc.h>

#include "../minipalembedded.h"

size_t minipal_embedded_get_current_thread_id(void)
{
    u64 threadId;
    svcGetThreadId(&threadId, CUR_THREAD_HANDLE);
    return (size_t)threadId;
}
