// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Espresso has no 64-bit load-reserve. Use a blocking lock across all three cores,
// including callers that have not yet attached to the runtime.
#include <pthread.h>
#include <stdlib.h>

static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER;

static inline unsigned irq_atomic_lock(void)
{
    if (pthread_mutex_lock(&s_lock) != 0)
    {
        abort();
    }
    return 0;
}

static inline void irq_atomic_unlock(unsigned state)
{
    (void)state;
    if (pthread_mutex_unlock(&s_lock) != 0)
    {
        abort();
    }
}

#define IRQ_ATOMIC_CUSTOM_LOCK
#define IRQ_ATOMIC_ALL_SIZES 0
#define IRQ_ATOMIC_ATTRIBUTES __attribute__((weak))
#include "../irqatomic.h"
