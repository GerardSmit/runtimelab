// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The PE headers and the import table of a Windows CE program. LLVM cannot write ARM-mode code to COFF objects, and its
// linker cannot make a PE file from ELF objects. A program is therefore linked as a static ELF file whose first bytes
// are these headers, and objcopy writes its memory image, which is the PE file. wince.ld defines the __pe symbols.
// The file offset of each section is its address in memory minus the image base, so the file and section alignments
// are equal.

    .section .pe.header, "a", %progbits
    .globl __pe_header
__pe_header:
    .ascii  "MZ"
    .space  58
    .long   pe_signature - __pe_header      // e_lfanew
pe_signature:
    .ascii  "PE\0\0"
    // The COFF header.
    .short  0x1c0                           // IMAGE_FILE_MACHINE_ARM
    .short  (sections_end - sections) / 40
    .long   0                               // TimeDateStamp
    .long   0
    .long   0
    .short  sections - optional_header
    // Relocations, line numbers and symbols stripped, executable, 32-bit. Windows CE loads every .exe at 0x10000 of
    // its own address space, so the program needs no base relocations.
    .short  0x010f
optional_header:
    .short  0x10b                           // PE32
    .byte   0, 0
    .long   __pe_text_size
    .long   __pe_data_file_size
    .long   __pe_bss_size
    .long   __pe_entry_rva
    .long   __pe_text_rva
    .long   __pe_data_rva
    .long   __pe_image_base
    .long   0x1000                          // SectionAlignment
    .long   0x1000                          // FileAlignment
    .short  4, 20                           // Operating system version
    .short  0, 0                            // Image version
    .short  4, 20                           // Subsystem version: Windows CE 4.2
    .long   0
    .long   __pe_image_size
    .long   __pe_headers_size
    .long   0                               // CheckSum
    .short  9                               // IMAGE_SUBSYSTEM_WINDOWS_CE_GUI
    .short  0
    .long   __pe_stack_reserve
    .long   0x1000
    .long   0x100000                        // Heap reserve
    .long   0x1000
    .long   0
    .long   16                              // Data directories
    .long   0, 0                            // Exports
    .long   __pe_imports_rva, __pe_imports_size
    .space  14 * 8
sections:
    .macro section name, size, rva, file_size, flags
1:  .ascii  "\name"
    .space  8 - (. - 1b)
    .long   \size, \rva, \file_size, \rva
    .long   0, 0
    .short  0, 0
    .long   \flags
    .endm
    section .text, __pe_text_size, __pe_text_rva, __pe_text_size, 0x60000020
    section .data, __pe_data_size, __pe_data_rva, __pe_data_file_size, 0xc0000040
sections_end:

// The import table. Each import has a stub, which C code calls by the name of the function with the prefix "ce_", so
// that the functions of coredll.dll don't replace those of the C library.
    .section .idata.directory, "aw", %progbits
    .long   __pe_ilt_rva, 0, 0, __pe_dll_name_rva, __pe_iat_rva
    .space  20
    .section .idata.ilt, "aw", %progbits
    .section .idata.iat, "aw", %progbits
    .section .idata.names, "aw", %progbits
    .globl __pe_dll_name
__pe_dll_name:
    .asciz  "COREDLL.dll"

    .macro import name, ordinal
    .section .idata.ilt
    .long   0x80000000 + \ordinal
    .section .idata.iat
.Liat_\name:
    .long   0x80000000 + \ordinal
    .section .text.ce_\name, "ax", %progbits
    .arm
    .balign 4
    .globl  ce_\name
    .type   ce_\name, %function
ce_\name:
    ldr     ip, 1f
    ldr     ip, [ip]
    bx      ip              // The function can be Thumb code, and ARMv4T only changes to that here.
1:  .long   .Liat_\name
    .size   ce_\name, . - ce_\name
    .endm

#include "imports.inc"

    .section .idata.ilt
    .long   0
    .section .idata.iat
    .long   0
    .section .note.GNU-stack, "", %progbits
