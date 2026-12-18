// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Managed code runs only on ARM9. Calico can preempt this thread on an
// interrupt, so preserve the previous interrupt mask across each operation.
#include <calico/system/irq.h>

static inline unsigned irq_atomic_lock(void) { return irqLock(); }
static inline void irq_atomic_unlock(unsigned state) { irqUnlock(state); }

#define IRQ_ATOMIC_CUSTOM_LOCK
#define IRQ_ATOMIC_ALL_SIZES 1
#define IRQ_ATOMIC_HAS_SYNC_BARRIER
#include "../irqatomic.h"
