// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Helpers of the native exception handling of LLVM code on macOS ARM64 (see NativeExceptionHandling.cpp).
// The layout of the context must match "NativeContext" there.

#define OFFSETOF__NativeContext__X19 (0 * 8)
#define OFFSETOF__NativeContext__Fp  (10 * 8)
#define OFFSETOF__NativeContext__Sp  (12 * 8)
#define OFFSETOF__NativeContext__D8  (14 * 8)

.subsections_via_symbols
.text

// void RhpLlvmCaptureNonvolatileContext(NativeContext* pContext)
//
// Stores the nonvolatile registers of the caller, and its stack pointer and program counter as they are after
// this call returns.
.globl _RhpLlvmCaptureNonvolatileContext
.private_extern _RhpLlvmCaptureNonvolatileContext
.p2align 2
_RhpLlvmCaptureNonvolatileContext:
        .cfi_startproc
        stp     x19, x20, [x0, #(OFFSETOF__NativeContext__X19 + 0 * 16)]
        stp     x21, x22, [x0, #(OFFSETOF__NativeContext__X19 + 1 * 16)]
        stp     x23, x24, [x0, #(OFFSETOF__NativeContext__X19 + 2 * 16)]
        stp     x25, x26, [x0, #(OFFSETOF__NativeContext__X19 + 3 * 16)]
        stp     x27, x28, [x0, #(OFFSETOF__NativeContext__X19 + 4 * 16)]
        stp     fp, lr, [x0, #OFFSETOF__NativeContext__Fp]
        mov     x9, sp
        stp     x9, lr, [x0, #OFFSETOF__NativeContext__Sp] // sp and pc
        stp     d8, d9, [x0, #(OFFSETOF__NativeContext__D8 + 0 * 16)]
        stp     d10, d11, [x0, #(OFFSETOF__NativeContext__D8 + 1 * 16)]
        stp     d12, d13, [x0, #(OFFSETOF__NativeContext__D8 + 2 * 16)]
        stp     d14, d15, [x0, #(OFFSETOF__NativeContext__D8 + 3 * 16)]
        ret
        .cfi_endproc

// void RhpLlvmRestoreNonvolatileContext(NativeContext* pContext, uint64_t selector)
//
// Resumes execution at a landing pad in the given context. A landing pad expects the native exception in x0, which
// is null here, and the selector of the catch clause in x1, where the second argument already is.
.globl _RhpLlvmRestoreNonvolatileContext
.private_extern _RhpLlvmRestoreNonvolatileContext
.p2align 2
_RhpLlvmRestoreNonvolatileContext:
        .cfi_startproc
        ldp     x19, x20, [x0, #(OFFSETOF__NativeContext__X19 + 0 * 16)]
        ldp     x21, x22, [x0, #(OFFSETOF__NativeContext__X19 + 1 * 16)]
        ldp     x23, x24, [x0, #(OFFSETOF__NativeContext__X19 + 2 * 16)]
        ldp     x25, x26, [x0, #(OFFSETOF__NativeContext__X19 + 3 * 16)]
        ldp     x27, x28, [x0, #(OFFSETOF__NativeContext__X19 + 4 * 16)]
        ldp     fp, lr, [x0, #OFFSETOF__NativeContext__Fp]
        ldp     x16, x17, [x0, #OFFSETOF__NativeContext__Sp] // sp and pc
        ldp     d8, d9, [x0, #(OFFSETOF__NativeContext__D8 + 0 * 16)]
        ldp     d10, d11, [x0, #(OFFSETOF__NativeContext__D8 + 1 * 16)]
        ldp     d12, d13, [x0, #(OFFSETOF__NativeContext__D8 + 2 * 16)]
        ldp     d14, d15, [x0, #(OFFSETOF__NativeContext__D8 + 3 * 16)]
        mov     x0, #0
        // The context is below the new stack pointer, so nothing can be read from it after this.
        mov     sp, x16
        br      x17
        .cfi_endproc
