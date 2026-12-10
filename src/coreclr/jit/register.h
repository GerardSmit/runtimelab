// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

<<<<<<< ours
// clang-format off

/*****************************************************************************/
/*****************************************************************************/
#ifndef REGDEF
#error  Must define REGDEF macro before including this file
#endif
#ifndef REGALIAS
#define REGALIAS(alias, realname)
#endif

#if defined(TARGET_XARCH)

#if defined(TARGET_X86)
/*
REGDEF(name, rnum,   mask, sname) */
REGDEF(EAX,     0,   0x01, "eax"   )
REGDEF(ECX,     1,   0x02, "ecx"   )
REGDEF(EDX,     2,   0x04, "edx"   )
REGDEF(EBX,     3,   0x08, "ebx"   )
REGDEF(ESP,     4,   0x10, "esp"   )
REGDEF(EBP,     5,   0x20, "ebp"   )
REGDEF(ESI,     6,   0x40, "esi"   )
REGDEF(EDI,     7,   0x80, "edi"   )
REGALIAS(RAX, EAX)
REGALIAS(RCX, ECX)
REGALIAS(RDX, EDX)
REGALIAS(RBX, EBX)
REGALIAS(RSP, ESP)
REGALIAS(RBP, EBP)
REGALIAS(RSI, ESI)
REGALIAS(RDI, EDI)

#else // !defined(TARGET_X86)

#define GPRMASK(x) (1ULL << (x))
/*
REGDEF(name, rnum,   mask, sname) */
REGDEF(RAX,     0, GPRMASK(0), "rax"   )
REGDEF(RCX,     1, GPRMASK(1), "rcx"   )
REGDEF(RDX,     2, GPRMASK(2), "rdx"   )
REGDEF(RBX,     3, GPRMASK(3), "rbx"   )
REGDEF(RSP,     4, GPRMASK(4), "rsp"   )
REGDEF(RBP,     5, GPRMASK(5), "rbp"   )
REGDEF(RSI,     6, GPRMASK(6), "rsi"   )
REGDEF(RDI,     7, GPRMASK(7), "rdi"   )
REGDEF(R8,      8, GPRMASK(8), "r8"    )
REGDEF(R9,      9, GPRMASK(9), "r9"    )
REGDEF(R10,    10, GPRMASK(10), "r10"   )
REGDEF(R11,    11, GPRMASK(11), "r11"   )
REGDEF(R12,    12, GPRMASK(12), "r12"   )
REGDEF(R13,    13, GPRMASK(13), "r13"   )
REGDEF(R14,    14, GPRMASK(14), "r14"   )
REGDEF(R15,    15, GPRMASK(15), "r15"   )
REGDEF(R16,    16, GPRMASK(16), "r16"   )
REGDEF(R17,    17, GPRMASK(17), "r17"   )
REGDEF(R18,    18, GPRMASK(18), "r18"   )
REGDEF(R19,    19, GPRMASK(19), "r19"   )
REGDEF(R20,    20, GPRMASK(20), "r20"   )
REGDEF(R21,    21, GPRMASK(21), "r21"   )
REGDEF(R22,    22, GPRMASK(22), "r22"   )
REGDEF(R23,    23, GPRMASK(23), "r23"   )
REGDEF(R24,    24, GPRMASK(24), "r24"   )
REGDEF(R25,    25, GPRMASK(25), "r25"   )
REGDEF(R26,    26, GPRMASK(26), "r26"   )
REGDEF(R27,    27, GPRMASK(27), "r27"   )
REGDEF(R28,    28, GPRMASK(28), "r28"   )
REGDEF(R29,    29, GPRMASK(29), "r29"   )
REGDEF(R30,    30, GPRMASK(30), "r30"   )
REGDEF(R31,    31, GPRMASK(31), "r31"   )

REGALIAS(EAX, RAX)
REGALIAS(ECX, RCX)
REGALIAS(EDX, RDX)
REGALIAS(EBX, RBX)
REGALIAS(ESP, RSP)
REGALIAS(EBP, RBP)
REGALIAS(ESI, RSI)
REGALIAS(EDI, RDI)

#endif // !defined(TARGET_X86)

#ifdef TARGET_AMD64
#define XMMBASE 32
#define XMMMASK(x) (1ULL << ((x)+XMMBASE))

#define KBASE 64
#define KMASK(x) (1ULL << ((x)))

#elif defined(TARGET_LLVM)
#define XMMBASE 16
#define XMMMASK(x) ((__int64)(1) << ((x)+XMMBASE))

#else // !TARGET_AMD64
#define XMMBASE 8
#define XMMMASK(x) ((int32_t)(1) << ((x)+XMMBASE))

#define KBASE 16
#define KMASK(x) ((int32_t)(1) << ((x)+KBASE))


#endif // !TARGET_AMD64

REGDEF(XMM0,    0+XMMBASE,  XMMMASK(0),   "mm0"  )
REGDEF(XMM1,    1+XMMBASE,  XMMMASK(1),   "mm1"  )
REGDEF(XMM2,    2+XMMBASE,  XMMMASK(2),   "mm2"  )
REGDEF(XMM3,    3+XMMBASE,  XMMMASK(3),   "mm3"  )
REGDEF(XMM4,    4+XMMBASE,  XMMMASK(4),   "mm4"  )
REGDEF(XMM5,    5+XMMBASE,  XMMMASK(5),   "mm5"  )
REGDEF(XMM6,    6+XMMBASE,  XMMMASK(6),   "mm6"  )
REGDEF(XMM7,    7+XMMBASE,  XMMMASK(7),   "mm7"  )

#ifdef TARGET_AMD64
REGDEF(XMM8,    8+XMMBASE,  XMMMASK(8),   "mm8"  )
REGDEF(XMM9,    9+XMMBASE,  XMMMASK(9),   "mm9"  )
REGDEF(XMM10,  10+XMMBASE,  XMMMASK(10),  "mm10" )
REGDEF(XMM11,  11+XMMBASE,  XMMMASK(11),  "mm11" )
REGDEF(XMM12,  12+XMMBASE,  XMMMASK(12),  "mm12" )
REGDEF(XMM13,  13+XMMBASE,  XMMMASK(13),  "mm13" )
REGDEF(XMM14,  14+XMMBASE,  XMMMASK(14),  "mm14" )
REGDEF(XMM15,  15+XMMBASE,  XMMMASK(15),  "mm15" )

REGDEF(XMM16,  16+XMMBASE,  XMMMASK(16),  "mm16" )
REGDEF(XMM17,  17+XMMBASE,  XMMMASK(17),  "mm17" )
REGDEF(XMM18,  18+XMMBASE,  XMMMASK(18),  "mm18" )
REGDEF(XMM19,  19+XMMBASE,  XMMMASK(19),  "mm19" )
REGDEF(XMM20,  20+XMMBASE,  XMMMASK(20),  "mm20" )
REGDEF(XMM21,  21+XMMBASE,  XMMMASK(21),  "mm21" )
REGDEF(XMM22,  22+XMMBASE,  XMMMASK(22),  "mm22" )
REGDEF(XMM23,  23+XMMBASE,  XMMMASK(23),  "mm23" )

REGDEF(XMM24,  24+XMMBASE,  XMMMASK(24),  "mm24" )
REGDEF(XMM25,  25+XMMBASE,  XMMMASK(25),  "mm25" )
REGDEF(XMM26,  26+XMMBASE,  XMMMASK(26),  "mm26" )
REGDEF(XMM27,  27+XMMBASE,  XMMMASK(27),  "mm27" )
REGDEF(XMM28,  28+XMMBASE,  XMMMASK(28),  "mm28" )
REGDEF(XMM29,  29+XMMBASE,  XMMMASK(29),  "mm29" )
REGDEF(XMM30,  30+XMMBASE,  XMMMASK(30),  "mm30" )
REGDEF(XMM31,  31+XMMBASE,  XMMMASK(31),  "mm31" )

#endif // !TARGET_AMD64

REGDEF(K0,     0+KBASE,    KMASK(0),     "k0"   )
REGDEF(K1,     1+KBASE,    KMASK(1),     "k1"   )
REGDEF(K2,     2+KBASE,    KMASK(2),     "k2"   )
REGDEF(K3,     3+KBASE,    KMASK(3),     "k3"   )
REGDEF(K4,     4+KBASE,    KMASK(4),     "k4"   )
REGDEF(K5,     5+KBASE,    KMASK(5),     "k5"   )
REGDEF(K6,     6+KBASE,    KMASK(6),     "k6"   )
REGDEF(K7,     7+KBASE,    KMASK(7),     "k7"   )

REGDEF(STK,    8+KBASE,    0x0000,       "STK"  )

// Ignore REG_* symbols defined in Android NDK
=======
>>>>>>> theirs
#if defined(TARGET_X86)
#include "registerx86.h"
#elif defined(TARGET_AMD64)
#include "registeramd64.h"
#elif defined(TARGET_ARM)
#include "registerarm.h"
#elif defined(TARGET_ARM64)
<<<<<<< ours
 #include "registerarm64.h"

#elif defined(TARGET_LLVM)

// WASM doesn't actually have any registers. But to avoid having to modify the frontend
// (in particular, fixing the assumption that "this" is always enregistered), we will
// pretend we have one register (both integer and FP, for simplicity).
//
REGDEF(R0,                          0, 0x001, "R0")
REGDEF(F0,                          1, 0x002, "F0")
REGDEF(LLVM,                        2, 0x004, "LLVM")
REGDEF(STK_CANDIDATE_UNCONDITIONAL, 3, 0x008, "SS_UNCONDITIONAL")
REGDEF(STK_CANDIDATE_TENTATIVE,     4, 0x010, "SS_TENTATIVE")
REGDEF(STK_CANDIDATE_COMMITED,      5, 0x020, "SS_COMMITED")
REGDEF(SHADOW_STACK_ARG,            6, 0x040, "SS_ARG")
REGDEF(ORIGINAL_SHADOW_STACK_ARG,   7, 0x080, "ORIGINAL_SS_ARG")
REGDEF(STK,                         8, 0x100, "SS")

=======
#include "registerarm64.h"
>>>>>>> theirs
#elif defined(TARGET_LOONGARCH64)
#include "registerloongarch64.h"
#elif defined(TARGET_RISCV64)
#include "registerriscv64.h"
#elif defined(TARGET_WASM)
#include "registerwasm.h"
#else
#error Unsupported or unset target architecture
#endif
