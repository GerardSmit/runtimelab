/* Licensed to the .NET Foundation under one or more agreements.
 * The .NET Foundation licenses this file to you under the MIT license. */

/* The ARM9 gate of the DS code overlay backend (eng/embedded/overlays). The planner
   emits a four-byte Thumb gate per movable method (backend.py gate_source); each one
   branches here, and overlay_enter loads the bank and returns the body address. */
.syntax unified
.arm
.section .itcm.overlay_gate,"ax"
.balign 4
.global overlay_gate
.type overlay_gate, %function
overlay_gate:
    /* Each four-byte Thumb gate captures its PC (gate address + 4).
       Subtract two bridge words for each complete 512-word group.
       Keep stack arguments at their original SP.
       The resident activation stack holds the caller's LR across the call. */
    push {r0-r3, ip, lr}
    ldr r0, =overlay_entries + 4
    sub r0, ip, r0
    lsr r0, r0, #2
    lsr r1, r0, #9
    sub r0, r0, r1, lsl #1
    mov r1, lr
    bl overlay_enter
    mov ip, r0
    pop {r0-r3}
    add sp, sp, #8
    blx ip
    push {r0-r3}
    bl overlay_leave
    mov ip, r0
    pop {r0-r3}
    bx ip
.size overlay_gate, .-overlay_gate
