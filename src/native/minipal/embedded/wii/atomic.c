// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Broadway has no 64-bit load-reserve, and devkitPPC has no libatomic, so clang calls library functions for the
// 64-bit atomics of the runtime and the managed code (Interlocked on long). With one core, masking interrupts
// makes each of them atomic, see irqatomic.h. The functions are weak: a host that links its own (for Rust's std,
// say) keeps those.
#define IRQ_ATOMIC_ALL_SIZES 0
#define IRQ_ATOMIC_ATTRIBUTES __attribute__((weak))
#include "../irqatomic.h"
