cmake_minimum_required(VERSION 3.26)

include(CheckCCompilerFlag)

project(LibsNative C)

if ("${CMAKE_CURRENT_SOURCE_DIR}" STREQUAL "${CMAKE_SOURCE_DIR}")
    # This is our root CMakeList.txt, so we need to set up some global settings and include the minipal here.
    include(../../../eng/native/configurepaths.cmake)
    include(${CLR_ENG_NATIVE_DIR}/configurecompiler.cmake)

    # NAOT-LLVM: Browser framework archives are shared with scalar NativeAOT applications.
    if (CLR_CMAKE_TARGET_BROWSER AND CLR_CMAKE_RUNTIME_CORECLR)
        add_compile_options(-mno-simd128)
    endif()

    add_subdirectory(${CLR_SRC_NATIVE_DIR}/minipal minipal)
endif()

include_directories(${CLR_SRC_NATIVE_DIR})

set(CMAKE_INCLUDE_CURRENT_DIR ON)

# TODO-LLVM: stub netdb for WASI preview 1; remove once the WASI libc has name resolution for threaded builds. See issue #411.
# NAOT-LLVM: threaded WASI (WasmEnableThreads) is WASI preview 1, whose libc has no name resolution ("netdb.h").
if (CLR_CMAKE_TARGET_WASI AND CLR_CMAKE_WASM_ENABLE_THREADS AND NOT CLR_CMAKE_WASI_COOPERATIVE_THREADS)
    include_directories(BEFORE ${CMAKE_CURRENT_SOURCE_DIR}/Common/wasi-threads)
endif ()

if (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
    set(STATIC_LIBS_ONLY 1)
    set(GEN_SHARED_LIB 0)
    add_definitions(-DGEN_PINVOKE=${GEN_PINVOKE})
    if (NOT STATIC_LIB_DESTINATION)
        if (BUILD_LIBS_NATIVE_BROWSER)
            set(STATIC_LIB_DESTINATION ${CMAKE_BINARY_DIR}/lib)
        else ()
            set(STATIC_LIB_DESTINATION .)
        endif ()
    endif ()
elseif (STATIC_LIBS_ONLY)
    # Suppress exporting of the PAL APIs
    add_definitions(-DPALEXPORT=EXTERN_C)

    set(GEN_SHARED_LIB 0)
    set(STATIC_LIB_DESTINATION lib)
else ()
    set(GEN_SHARED_LIB 1)
    set(STATIC_LIB_DESTINATION .)
endif ()

if (CLR_CMAKE_TARGET_UNIX OR CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
    set(CMAKE_MACOSX_RPATH ON)
    if (CLR_CMAKE_TARGET_APPLE_MOBILE)
        set(CMAKE_BUILD_WITH_INSTALL_NAME_DIR ON)
        set(CMAKE_INSTALL_NAME_DIR "@rpath")
    endif ()

    set(CMAKE_INSTALL_PREFIX $ENV{__CMakeBinDir})
    set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -std=gnu99 -Wno-declaration-after-statement")

    if (CLR_CMAKE_TARGET_BROWSER)
        set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -Wno-pre-c11-compat")
    endif()

    add_compile_options(-I${CMAKE_CURRENT_SOURCE_DIR}/Common)
    add_compile_options(-I${CMAKE_CURRENT_BINARY_DIR}/Common)

    if (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
        # NativeAOT-LLVM enables -Weverything but these will cause failures so disable individually
        add_compile_options(-Wno-unused-parameter -Wno-declaration-after-statement)
        set(GEN_SHARED_LIB 0)
        set(STATIC_LIB_DESTINATION .)
    endif ()

    if (CLR_CMAKE_TARGET_WASI)
        set(HOST_WASI 1)
        add_compile_options(-Wno-unused-parameter)
        add_compile_options(-Wno-gnu-statement-expression)
        add_compile_options(-DHOST_WASI)
        add_compile_options(-D_WASI_EMULATED_PROCESS_CLOCKS)
        add_compile_options(-D_WASI_EMULATED_SIGNAL)
        add_compile_options(-D_WASI_EMULATED_MMAN)
        add_compile_options(-D_WASI_EMULATED_PTHREAD)
    endif ()

    if (CLR_CMAKE_TARGET_ANDROID)
        if (CROSS_ROOTFS)
            include_directories(SYSTEM "${CROSS_ROOTFS}/usr/include")
        endif ()
    endif ()

    string(TOUPPER ${CMAKE_BUILD_TYPE} UPPERCASE_CMAKE_BUILD_TYPE)

    if (UPPERCASE_CMAKE_BUILD_TYPE STREQUAL DEBUG OR UPPERCASE_CMAKE_BUILD_TYPE STREQUAL CHECKED)
        if (UPPERCASE_CMAKE_BUILD_TYPE STREQUAL DEBUG)
            add_compile_options(-O0)
        elseif (UPPERCASE_CMAKE_BUILD_TYPE STREQUAL CHECKED)
            add_compile_options(-O2)
        endif ()

        add_definitions(-DDEBUG)
    elseif (UPPERCASE_CMAKE_BUILD_TYPE STREQUAL RELEASE)
        if(CLR_CMAKE_TARGET_ANDROID)
            # -O2 optimization generates faster/smaller code on Android
            # TODO: This duplicates the settings in eng/native/configureoptimization.cmake, we should unify it
            add_compile_options (-O2)
        elseif (CLR_CMAKE_TARGET_BROWSER)
            add_compile_options (-Oz)
        else()
            add_compile_options (-O3)
        endif ()
    else ()
        message(FATAL_ERROR "Unknown build type. Set CMAKE_BUILD_TYPE to DEBUG or RELEASE.")
    endif ()

    if (CLR_CMAKE_TARGET_APPLE)
        add_definitions(-D__APPLE_USE_RFC_3542)
    endif ()

    if (CLR_CMAKE_TARGET_LINUX OR CLR_CMAKE_TARGET_HAIKU)
        set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -D_GNU_SOURCE")
    endif ()
else ()
    set(CMAKE_SHARED_LIBRARY_PREFIX "")
    add_subdirectory(System.Globalization.Native)
endif ()

add_subdirectory(System.IO.Compression.Native)

# NAOT-LLVM: NativeAOT does not use the CoreCLR browser shims, so they are off unless asked for.
option(NAOT_LLVM_BUILD_BROWSER_SHIMS "Build the CoreCLR browser native shims" OFF)
if (CLR_CMAKE_TARGET_BROWSER AND BUILD_LIBS_NATIVE_BROWSER AND NAOT_LLVM_BUILD_BROWSER_SHIMS)
    add_subdirectory(System.Native.Browser)
    if (NOT CORERUN_LIBS_ONLY)
        add_subdirectory(System.Runtime.InteropServices.JavaScript.Native)
    endif ()
endif ()

if (CLR_CMAKE_TARGET_UNIX OR CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
    include(configure.cmake)

    if (NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI AND NOT CLR_CMAKE_TARGET_IOS AND NOT CLR_CMAKE_TARGET_TVOS)
        add_subdirectory(System.IO.Ports.Native)
    endif ()

    if (CMAKE_C_COMPILER_ID MATCHES "Clang")
        add_compile_options(-Weverything)
        add_compile_options(-Wno-format-nonliteral)
        add_compile_options(-Wno-disabled-macro-expansion)
        add_compile_options(-Wno-padded)
        add_compile_options(-Wno-empty-translation-unit)
        add_compile_options(-Wno-cast-align)
        add_compile_options(-Wno-typedef-redefinition)
        add_compile_options(-Wno-thread-safety-analysis)
        add_compile_options($<$<CONFIG:Debug>:-glldb>) # NAOT-LLVM: LLDB debug info only for Debug builds
        add_compile_options(-Wno-c11-extensions)

        check_c_compiler_flag(-Wpre-c11-compat COMPILER_SUPPORTS_W_PRE_C11_COMPAT)
        if (COMPILER_SUPPORTS_W_PRE_C11_COMPAT)
            add_compile_options(-Wno-pre-c11-compat)
        endif()

        if (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
            # NAOT-LLVM: the Emscripten and WASI SDK compilers are newer than the ones the upstream list was tuned for.
            # TODO-LLVM: fix the reasons for these warnings in the native libraries instead of disabling them.
            add_compile_options(-Wno-unsafe-buffer-usage)
            add_compile_options(-Wno-cast-function-type-strict)
            add_compile_options(-Wno-strict-prototypes)
            add_compile_options(-Wno-null-conversion)
            add_compile_options(-Wno-jump-misses-init)
            add_compile_options(-Wno-c++-keyword)
            add_compile_options(-Wno-implicit-int-enum-cast)
            add_compile_options(-Wno-implicit-void-ptr-cast)
            add_compile_options(-Wno-unused-but-set-variable)
        endif ()
    endif ()

    add_subdirectory(System.Native)
    add_subdirectory(System.Globalization.Native)

    if (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
        # skip for now
    elseif (CLR_CMAKE_TARGET_APPLE)
        if (NOT CLR_CMAKE_TARGET_TVOS) # no gssapi on tvOS, see https://developer.apple.com/documentation/gss
            add_subdirectory(System.Net.Security.Native)
        endif ()

        add_subdirectory(System.Security.Cryptography.Native.Apple)
    elseif (CLR_CMAKE_TARGET_ANDROID AND NOT FORCE_ANDROID_OPENSSL)
        add_subdirectory(System.Security.Cryptography.Native.Android)
    elseif (FORCE_ANDROID_OPENSSL)
        add_subdirectory(System.Security.Cryptography.Native)
    else ()
        add_subdirectory(System.Net.Security.Native)
        add_subdirectory(System.Security.Cryptography.Native)
    endif ()
endif ()
