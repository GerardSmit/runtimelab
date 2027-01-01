// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The common stub of the thunks of linux-armv6 in ARM state. It does what "arm/InteropThunksHelpers.S" does for linux-arm,
// which is Thumb-2 code.

    .syntax unified
    .arm
    .text

// RhCommonStub
//
// Custom calling convention: r12 has the address of the thunk's data block (the thunk branched here with "ldr pc",
// which kept r12).
    .globl  RhCommonStub
    .hidden RhCommonStub
    .type   RhCommonStub, %function
    .p2align 2
RhCommonStub:
    .fnstart
    .save   {r0-r4, lr}
    push    {r0-r4, lr}
    .vsave  {d0-d7}
    vpush   {d0-d7}                 // Capture the floating point argument registers

    mov     r4, r12

    ldr     r0, [r4]                // The context of the thunk
    bl      RhpArmV6SetThunkContext

    ldr     r12, [r4, #4]           // The target address
    vpop    {d0-d7}
    pop     {r0-r4, lr}
    bx      r12
    .fnend
    .size   RhCommonStub, . - RhCommonStub

// IntPtr RhGetCommonStubAddress()
    .globl  RhGetCommonStubAddress
    .type   RhGetCommonStubAddress, %function
    .p2align 2
RhGetCommonStubAddress:
    ldr     r0, 1f
0:
    add     r0, pc, r0
    bx      lr
1:
    .word   RhCommonStub - (0b + 8)
    .size   RhGetCommonStubAddress, . - RhGetCommonStubAddress

    .section .note.GNU-stack,"",%progbits
