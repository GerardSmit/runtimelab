# NAOT-LLVM: the embedded platform family: systems without virtual memory, signals, a dynamic linker or procfs, on newlib
# or a similar C library (Nintendo DS, 3DS, PS Vita, PSP, GameCube, Wii and Wii U, and bare-metal or RTOS boards would share it).
# An embedded platform is any CLR_CMAKE_TARGET_OS with a CMake toolchain file in eng/native/embedded, which
# gen-buildsys.sh passes to CMake. They are cross compiled with bare-metal toolchains, so the target also names the host.
# Every embedded platform builds the runtime with the ARM model, because its managed code is compiled for linux-arm (or
# armeb), whose layouts the ABI of the platform shares, whatever its CPU.
#
# Included by configureplatform.cmake. configurecompiler.cmake calls naot_embedded_add_compile_definitions.
#
# The toolchain file of an embedded platform can set:
#   NAOT_EMBEDDED_SMALL_GC_SEGMENTS  the GC reserves small segments (FEATURE_SMALL_GC_SEGMENTS), for platforms whose GC
#                                    window is a few MB of memory taken at startup.
#   NAOT_EMBEDDED_PLATFORM_DIR     source folder for platforms sharing the same PAL (defaults to the target OS).
#   NAOT_EMBEDDED_GC_DIR           GC source folder when only the GC layer is shared.
#   NAOT_EMBEDDED_TRYRUN             the platform's answers to the checks that cannot run when cross compiling (see
#                                    tryrun.embedded.cmake).

if(DEFINED CLR_CMAKE_TARGET_OS AND NOT CLR_CMAKE_TARGET_OS STREQUAL "" AND EXISTS "${CMAKE_CURRENT_LIST_DIR}/embedded/${CLR_CMAKE_TARGET_OS}.toolchain.cmake")
    string(TOUPPER "${CLR_CMAKE_TARGET_OS}" naot_embedded_os)

    if(NOT DEFINED NAOT_EMBEDDED_PLATFORM_DIR)
        set(NAOT_EMBEDDED_PLATFORM_DIR ${CLR_CMAKE_TARGET_OS})
    endif()

    if(NOT DEFINED NAOT_EMBEDDED_GC_DIR)
        set(NAOT_EMBEDDED_GC_DIR ${NAOT_EMBEDDED_PLATFORM_DIR})
    endif()

    set(CLR_CMAKE_HOST_OS ${CLR_CMAKE_TARGET_OS})
    set(CLR_CMAKE_HOST_UNIX 1)
    # TODO-LLVM: the embedded platforms whose CPU is not ARM build the runtime with the ARM model; remove once ILC and
    #   the LLVM JIT target MIPS32 and PowerPC32. See issue #428.
    set(CLR_CMAKE_HOST_UNIX_ARM 1)
    set(CLR_CMAKE_HOST_${naot_embedded_os} 1)
    set(CLR_CMAKE_HOST_EMBEDDED 1)

    # The embedded platforms share an OS layer on newlib, without mmap, signals or a dynamic linker. Only the NativeAOT
    # runtime for the LLVM backend and part of System.Native are built for them.
    set(CLR_CMAKE_TARGET_UNIX 1)
    set(CLR_CMAKE_TARGET_${naot_embedded_os} 1)
    set(CLR_CMAKE_TARGET_EMBEDDED 1)
endif()

macro(naot_embedded_add_compile_definitions)
    if(CLR_CMAKE_TARGET_EMBEDDED)
        string(TOUPPER "${CLR_CMAKE_TARGET_OS}" naot_embedded_os)
        add_compile_definitions($<$<NOT:$<BOOL:$<TARGET_PROPERTY:IGNORE_DEFAULT_TARGET_OS>>>:TARGET_${naot_embedded_os}>)
        add_compile_definitions($<$<NOT:$<BOOL:$<TARGET_PROPERTY:IGNORE_DEFAULT_TARGET_OS>>>:TARGET_EMBEDDED>)
        # The runtime and the GC test BIGENDIAN to pick their byte order, as minipal's configure.cmake does.
        if(CMAKE_C_BYTE_ORDER STREQUAL "BIG_ENDIAN")
            add_compile_definitions(BIGENDIAN)
        endif()
        # NAOT-LLVM: Only the 32-bit embedded workstation GC supports compact headers.
        if(NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS)
            if(NOT CMAKE_SIZEOF_VOID_P EQUAL 4)
                message(FATAL_ERROR "Compact object headers require a 32-bit embedded target")
            endif()
            add_compile_definitions(FEATURE_COMPACT_OBJECT_HEADERS)
        endif()
        if(CLR_CMAKE_TARGET_NDS)
            foreach(option STW_GC SWEEP_LOH INTEGER_IO)
                if(NAOT_NDS_${option})
                    add_compile_definitions(NAOT_NDS_${option})
                endif()
            endforeach()
        endif()
        if(NAOT_EMBEDDED_SMALL_GC_SEGMENTS)
            add_compile_definitions(FEATURE_SMALL_GC_SEGMENTS)
            if(COMMAND naot_embedded_configure_gc)
                naot_embedded_configure_gc()
            endif()
        endif()
    endif()
endmacro()
