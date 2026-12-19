// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once
#include <stdbool.h>

#define HORIZON_BARRIER_PRIORITY 0x18

#ifdef __cplusplus
extern "C" {
#endif
bool minipal_horizon_can_attach(void);
bool minipal_horizon_multicore(void);

// TODO-LLVM: only trusts a positive core number because some emulators leave r0 unchanged; remove once the
// supported emulators return the result. See issue #460.
// Some emulators leave r0 unchanged for this SVC. Require positive
// identification of core 2 before exposing it to managed threads.
static inline int minipal_horizon_cpu(void)
{
    register int cpu asm("r0") = 0;
    __asm__ volatile("svc 0x11" : "+r"(cpu) : : "r1", "r2", "r3", "r12", "memory");
    return cpu;
}
#ifdef __cplusplus
}
#endif
