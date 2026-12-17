// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The Vita toolchain targets Cortex-A9 with NEON. Do not assume a 16-byte
// alignment for managed values or pass vectors across the managed ABI.
#define NEON_BINARY(name, element, op)                                 \
    void name(void* left, const void* right)                           \
    {                                                                  \
        typedef element Vector __attribute__((vector_size(16)));       \
        Vector a, b;                                                   \
        __builtin_memcpy(&a, left, 16);                                \
        __builtin_memcpy(&b, right, 16);                               \
        a = a op b;                                                    \
        __builtin_memcpy(left, &a, 16);                                \
    }

NEON_BINARY(RhpSimdAddSingle, float, +)
NEON_BINARY(RhpSimdSubtractSingle, float, -)
NEON_BINARY(RhpSimdMultiplySingle, float, *)
NEON_BINARY(RhpSimdAddByte, unsigned char, +)
NEON_BINARY(RhpSimdSubtractByte, unsigned char, -)
NEON_BINARY(RhpSimdMultiplyByte, unsigned char, *)
NEON_BINARY(RhpSimdAddInt16, unsigned short, +)
NEON_BINARY(RhpSimdSubtractInt16, unsigned short, -)
NEON_BINARY(RhpSimdMultiplyInt16, unsigned short, *)
NEON_BINARY(RhpSimdAddInt32, unsigned int, +)
NEON_BINARY(RhpSimdSubtractInt32, unsigned int, -)
NEON_BINARY(RhpSimdMultiplyInt32, unsigned int, *)
