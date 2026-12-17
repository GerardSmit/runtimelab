// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// clang's integrated assembler does not recognize Gekko mnemonics. Encode
// psq_l/psq_st with W=0, GQR0 (float pairs), and use volatile f0 and f1.
// The "b" constraint excludes r0, which would mean a zero base address.
#define PAIRED_BINARY(name, op)                                         \
    void name(void* left, const void* right)                            \
    {                                                                   \
        __asm__ volatile(                                               \
            ".long 0xe0000000 | (%0 << 16)\n" /* psq_l f0,0(left) */    \
            ".long 0xe0200000 | (%1 << 16)\n" /* psq_l f1,0(right) */   \
            ".long " #op "\n"                                         \
            ".long 0xf0000000 | (%0 << 16)\n" /* psq_st f0,0(left) */   \
            ".long 0xe0000008 | (%0 << 16)\n"                          \
            ".long 0xe0200008 | (%1 << 16)\n"                          \
            ".long " #op "\n"                                         \
            ".long 0xf0000008 | (%0 << 16)\n"                          \
            : : "b"(left), "b"(right) : "fr0", "fr1", "memory");         \
    }

PAIRED_BINARY(RhpSimdAddSingle, 0x1000082a) // ps_add f0,f0,f1
PAIRED_BINARY(RhpSimdSubtractSingle, 0x10000828) // ps_sub f0,f0,f1
PAIRED_BINARY(RhpSimdMultiplySingle, 0x10000072) // ps_mul f0,f0,f1
