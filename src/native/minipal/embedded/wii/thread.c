// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <pthread.h>

#include "../minipalembedded.h"

// libogc's pthread_t is the address of the thread's control block, which is unique for as long as the thread lives.
size_t minipal_embedded_get_current_thread_id(void)
{
    return (size_t)(void*)pthread_self();
}
