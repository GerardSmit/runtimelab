// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The entry points from Windows CE, which aligns the stack to 4 bytes, and the thread pointer.

    .arm
    .section .text.wince_start, "ax", %progbits
    .globl wince_start
    .type  wince_start, %function
wince_start:
    mov     r0, sp
    bic     sp, sp, #7
    b       wince_main
    .size   wince_start, . - wince_start

    .section .text.wince_thread_entry, "ax", %progbits
    .globl wince_thread_entry
    .type  wince_thread_entry, %function
wince_thread_entry:
    push    {r4, lr}
    mov     r4, sp
    mov     r1, sp
    bic     sp, sp, #7
    bl      wince_thread_main
    mov     sp, r4
    pop     {r4, lr}
    bx      lr
    .size   wince_thread_entry, . - wince_thread_entry

// Calls a window procedure with an aligned stack. The host defines wince_window_proc.
    .weak   wince_window_proc
    .section .text.wince_window_entry, "ax", %progbits
    .globl wince_window_entry
    .type  wince_window_entry, %function
wince_window_entry:
    push    {r4, lr}
    mov     r4, sp
    bic     sp, sp, #7
    bl      wince_window_proc
    mov     sp, r4
    pop     {r4, lr}
    bx      lr
    .size   wince_window_entry, . - wince_window_entry

// The thread pointer is in a slot of TlsAlloc. Windows CE keeps the address of the slots of the current thread at the
// start of the page that it maps at 0xffffc800 in every process, where the inline TlsGetValue of its own headers reads
// it. Only r0, ip, lr and the flags may change.
    .section .text.__aeabi_read_tp, "ax", %progbits
    .globl __aeabi_read_tp
    .type  __aeabi_read_tp, %function
__aeabi_read_tp:
    ldr     ip, =0xffffc800
    ldr     r0, =wince_tls_slot
    ldr     ip, [ip]
    ldr     r0, [r0]
    ldr     r0, [ip, r0, lsl #2]
    cmp     r0, #0
    bxne    lr
    push    {r1-r3, lr}
    mov     r0, sp
    bl      wince_attach_thread
    pop     {r1-r3, lr}
    bx      lr
    .size   __aeabi_read_tp, . - __aeabi_read_tp
    .pool
    .section .note.GNU-stack, "", %progbits
