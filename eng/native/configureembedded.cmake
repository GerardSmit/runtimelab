# NAOT-LLVM: the embedded platform family: systems without virtual memory, signals, a dynamic linker or procfs, on newlib
# or a similar C library (Nintendo DS, 3DS, Switch, PS Vita, PSP, GameCube, Wii and Wii U, and bare-metal or RTOS boards
# would share it).
# An embedded platform is any CLR_CMAKE_TARGET_OS with a CMake toolchain file in eng/native/embedded, which
# gen-buildsys.sh passes to CMake. They are cross compiled with bare-metal toolchains, so the target also names the host.
# An embedded platform whose CPU is AArch64 (the toolchain file's CMAKE_SYSTEM_PROCESSOR) builds the runtime with the
# ARM64 model, for managed code compiled for linux-arm64. Every other embedded platform builds the runtime with the ARM
# model, because its managed code is compiled for linux-arm (or armeb), whose layouts the ABI of the platform shares,
# whatever its CPU.
#
# Included by configureplatform.cmake. configurecompiler.cmake calls naot_embedded_add_compile_definitions.
#
# The toolchain file of an embedded platform can set:
#   NAOT_EMBEDDED_SMALL_GC_SEGMENTS  the GC reserves small segments (FEATURE_SMALL_GC_SEGMENTS), for platforms whose GC
#                                    window is a few MB of memory taken at startup.
#   NAOT_EMBEDDED_PLATFORM_DIR     source folder for platforms sharing the same PAL (defaults to the target OS).
#   NAOT_EMBEDDED_GC_DIR           GC source folder when only the GC layer is shared.
#   NAOT_EMBEDDED_STACK_SIZE_GRANULARITY  the thread stacks that the runtime and System.Native create are a multiple of
#                                         this size, for platforms whose pthreads only take whole pages.
#   NAOT_EMBEDDED_TRYRUN             the platform's answers to the checks that cannot run when cross compiling (see
#                                    tryrun.embedded.cmake).
#   NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE  the buffer of Stream.CopyTo in bytes (0, the default, keeps the library's).
#                                    The SDK carries it as an ILC substitution (stream-buffers.xml).
#   naot_embedded_gc_defaults and naot_embedded_gc_tuning_defaults (embedded/gcsettings.cmake)  the GC window, its
#                                    segments and the collector tuning for a small window.

# The shared embedded scripts and templates (eng/embedded).
set(NAOT_EMBEDDED_ENG_DIR "${CMAKE_CURRENT_LIST_DIR}/../embedded")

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
    if(CMAKE_SYSTEM_PROCESSOR STREQUAL "aarch64")
        set(CLR_CMAKE_HOST_UNIX_ARM64 1)
    else()
        # TODO-LLVM: the embedded platforms whose CPU is not ARM build the runtime with the ARM model; remove once ILC
        #   and the LLVM JIT target MIPS32 and PowerPC32. See issue #428.
        set(CLR_CMAKE_HOST_UNIX_ARM 1)
    endif()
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
        # Leave explicitly requested native stacks alone. A shadow stack cap is opt-in.
        foreach(kind THREAD SHADOW)
            set(stack_option NAOT_EMBEDDED_${kind}_STACK_SIZE_KB)
            if(DEFINED ${stack_option})
                set(kb "${${stack_option}}")
                if(NOT kb MATCHES "^[1-9][0-9]*$" OR kb LESS 4 OR kb GREATER 1048576)
                    message(FATAL_ERROR "${stack_option} must be 4..1048576 KiB")
                endif()
                add_compile_definitions(${stack_option}=${kb})
            endif()
        endforeach()
        if(NAOT_EMBEDDED_MULTICORE)
            if(NOT (CLR_CMAKE_TARGET_WIIU OR CLR_CMAKE_TARGET_HORIZON))
                message(FATAL_ERROR "NAOT_EMBEDDED_MULTICORE requires Wii U or 3DS")
            endif()
            message(WARNING "Experimental multicore runtime. Hardware validation remains open.")
            add_compile_definitions(NAOT_EMBEDDED_MULTICORE)
        endif()
        if(CLR_CMAKE_TARGET_NDS)
            foreach(limit MIN MAX)
                if(NOT NAOT_EMBEDDED_THREADPOOL_${limit} MATCHES "^[1-9][0-9]*$" OR NAOT_EMBEDDED_THREADPOOL_${limit} GREATER 32767)
                    message(FATAL_ERROR "Invalid thread pool ${limit}")
                endif()
            endforeach()
            if(NAOT_EMBEDDED_THREADPOOL_MIN GREATER NAOT_EMBEDDED_THREADPOOL_MAX)
                message(FATAL_ERROR "Invalid thread pool limits")
            endif()
            file(WRITE "${CMAKE_BINARY_DIR}/embedded-threads.txt"
                "${NAOT_EMBEDDED_THREADPOOL_MIN} ${NAOT_EMBEDDED_THREADPOOL_MAX}\n")
            foreach(option STW_GC SWEEP_LOH INTEGER_IO)
                if(NAOT_NDS_${option})
                    add_compile_definitions(NAOT_NDS_${option})
                endif()
            endforeach()
        endif()
        set(NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE 0 CACHE STRING "Stream.CopyTo buffer in bytes, 0 for the default")
        if(NOT NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE MATCHES "^[0-9]+$" OR NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE GREATER 81920)
            message(FATAL_ERROR "NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE must be 0..81920 bytes")
        endif()
        if(NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE GREATER 0)
            configure_file("${NAOT_EMBEDDED_ENG_DIR}/stream-buffers.xml.in" "${CMAKE_BINARY_DIR}/stream-buffers.xml" @ONLY)
        else()
            file(REMOVE "${CMAKE_BINARY_DIR}/stream-buffers.xml")
        endif()
        if(NAOT_EMBEDDED_SMALL_GC_SEGMENTS)
            add_compile_definitions(FEATURE_SMALL_GC_SEGMENTS)
            if(COMMAND naot_embedded_configure_gc)
                naot_embedded_configure_gc()
            endif()
        endif()
        if(NAOT_EMBEDDED_STACK_SIZE_GRANULARITY)
            add_compile_definitions(EMBEDDED_STACK_SIZE_GRANULARITY=${NAOT_EMBEDDED_STACK_SIZE_GRANULARITY})
        endif()
    endif()
endmacro()
