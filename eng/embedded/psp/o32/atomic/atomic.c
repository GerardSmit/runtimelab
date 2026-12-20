/*
 * libatomic for the PSP (o32): the atomic library functions that mask interrupts, see irqatomic.h. The Allegrex
 * has ll/sc for 32-bit words only, and pspdev's gcc does not use them, so every __atomic_* and __sync_* library
 * call lands here.
 */
#define IRQ_ATOMIC_ALL_SIZES 1
#include "irqatomic.h"
