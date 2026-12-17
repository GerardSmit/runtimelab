// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Allegrex VFPU. Managed temporaries are word aligned, so use four lv.s
// and sv.s instructions instead of the 16-byte aligned lv.q and sv.q.
#define VFPU_BINARY(name, instruction)                                  \
    void name(void* left, const void* right)                             \
    {                                                                    \
        __asm__ volatile(                                                \
            "lv.s S000, 0(%0)\nlv.s S001, 4(%0)\n"                      \
            "lv.s S002, 8(%0)\nlv.s S003, 12(%0)\n"                     \
            "lv.s S010, 0(%1)\nlv.s S011, 4(%1)\n"                      \
            "lv.s S012, 8(%1)\nlv.s S013, 12(%1)\n"                     \
            instruction " C000, C000, C010\n"                            \
            "sv.s S000, 0(%0)\nsv.s S001, 4(%0)\n"                      \
            "sv.s S002, 8(%0)\nsv.s S003, 12(%0)\nvsync\n"              \
            : : "r"(left), "r"(right) : "memory");                      \
    }

VFPU_BINARY(RhpSimdAddSingle, "vadd.q")
VFPU_BINARY(RhpSimdSubtractSingle, "vsub.q")
VFPU_BINARY(RhpSimdMultiplySingle, "vmul.q")
