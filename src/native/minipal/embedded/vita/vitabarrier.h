// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef HAVE_MINIPAL_VITA_BARRIER_H
#define HAVE_MINIPAL_VITA_BARRIER_H

// The user cores of the PS Vita. The fourth core is the system's.
#define MINIPAL_VITA_USER_CORE_COUNT 3

// The priority of the threads of the process-wide memory barrier (see barrier.c): SCE_KERNEL_HIGHEST_PRIORITY_USER,
// which VitaSDK does not define. A lower number is a higher priority, and the barrier only preempts threads with
// a number above this one. The runtime refuses to run managed code on other threads.
#define MINIPAL_VITA_BARRIER_PRIORITY 64

#endif // HAVE_MINIPAL_VITA_BARRIER_H
