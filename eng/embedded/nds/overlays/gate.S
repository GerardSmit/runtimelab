/* Licensed to the .NET Foundation under one or more agreements.
 * The .NET Foundation licenses this file to you under the MIT license. */
.syntax unified
.arm
.text
.balign 4
.global nds_gate
.type nds_gate, %function
nds_gate:
    /* ip is the entry index. Keep stack arguments at their original SP.
       The resident activation stack holds the caller's LR across the call. */
    push {r0-r3, ip, lr}
    mov r0, ip
    mov r1, lr
    bl nds_enter
    mov ip, r0
    pop {r0-r3}
    add sp, sp, #8
    blx ip
    push {r0-r3}
    bl nds_leave
    mov ip, r0
    pop {r0-r3}
    bx ip
.size nds_gate, .-nds_gate
