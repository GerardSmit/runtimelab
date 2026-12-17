// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// ARM11 has packed byte and halfword arithmetic in general-purpose registers.
// CoreLib passes word-aligned local copies. Use memcpy to avoid aliasing
// their element type while allowing one word load per operand.
#define PACKED_BINARY(name, instruction)                               \
    void name(unsigned* left, const unsigned* right)                    \
    {                                                                  \
        for (int i = 0; i < 4; i++)                                   \
        {                                                              \
            unsigned a, b;                                             \
            __builtin_memcpy(&a, left + i, 4);                         \
            __builtin_memcpy(&b, right + i, 4);                        \
            __asm__(instruction " %0,%1,%2" : "=r"(a) : "r"(a), "r"(b) : "cc"); \
            __builtin_memcpy(left + i, &a, 4);                         \
        }                                                              \
    }

PACKED_BINARY(RhpSimdAddByte, "uadd8")
PACKED_BINARY(RhpSimdSubtractByte, "usub8")
PACKED_BINARY(RhpSimdAddInt16, "uadd16")
PACKED_BINARY(RhpSimdSubtractInt16, "usub16")
