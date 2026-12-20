cmake_minimum_required(VERSION 3.26)

project(Tests)

include(../../eng/native/configurepaths.cmake)
include(${CLR_ENG_NATIVE_DIR}/configurecompiler.cmake)

include_directories("${CLR_SRC_NATIVE_DIR}")

add_subdirectory(${CLR_SRC_NATIVE_DIR}/minipal minipal)
list(APPEND LINK_LIBRARIES_ADDITIONAL PRIVATE minipal)

# Add this subdir. We install the headers for the jit.
add_subdirectory(${CLR_REPO_ROOT_DIR}/src/coreclr/pal/prebuilt/inc ${CLR_ARTIFACTS_OBJ_DIR}/coreclr/pal/prebuilt/inc)

set(INC_PLATFORM_DIR ${CMAKE_CURRENT_SOURCE_DIR}/Common/Platform)
if (CLR_CMAKE_TARGET_WIN32)
    add_definitions(-DWINDOWS)
endif()

# Compile options

if (CLR_CMAKE_HOST_WIN32)
    # 4100 - unreferenced formal parameter
    # 4242 - conversion from 'type1' to 'type2', possible loss of data
    # 4244 - conversion from 'type1' to 'type2', possible loss of data
    # 4514 - unreferenced inline function has been removed
    # 4625 - copy constructor was implicitly defined as deleted because a base class copy constructor is inaccessible or deleted
    # 4626 - assignment operator was implicitly defined as deleted because a base class assignment operator is inaccessible or deleted
    # 4668 - 'symbol' is not defined as a preprocessor macro, replacing with '0' for 'directives'
    # 4710 - function not inlined
    # 4711 - 'function' selected for inline expansion
    # 4774 - format string expected in argument number is not a string literal
    # 4820 - bytes padding added after construct 'member_name'
    # 5025 - move assignment operator was implicitly defined as deleted
    # 5026 - move constructor was implicitly defined as deleted
    # 5027 - move assignment operator was implicitly defined as deleted
    # 5039 - pointer or reference to potentially throwing function passed to extern C function under -EHc. Undefined behavior may occur if this function throws an exception.
    add_compile_options(-wd4100 -wd4242 -wd4244 -wd4514 -wd4625 -wd4626 -wd4668 -wd4710 -wd4711 -wd4774 -wd4820 -wd5025 -wd5026 -wd5027 -wd5039)

    set_property(DIRECTORY PROPERTY CLR_EH_OPTION /EHa) # enable C++ EH (w/ SEH exceptions)
endif()

# NativeAOT-LLVM: by default, build static libraries when targeting Browser or Wasi.
if (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
    set(TEST_LIBRARY_DESTINATION lib)
else()
    set(TEST_LIBRARY_DESTINATION bin)
    set(BUILD_SHARED_LIBS ON)
endif()

if (CLR_CMAKE_NATIVEAOT_LLVM_SMOKE_TESTS)
    # NAOT-LLVM: build only the native dependencies of the LLVM smoke tests, using the platform's shared library ABI.
    add_subdirectory(nativeaot/SmokeTests/PInvoke)
    add_subdirectory(nativeaot/SmokeTests/SharedLibrary)
    return()
elseif (CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI)
    # TODO-LLVM: the native test directories built for WebAssembly are selected here; remove once the shared CMake files support WebAssembly targets. See issue #422.
    # NativeAOT-LLVM: only compile the native parts of the tests that run on WebAssembly. The other native test
    # directories with a CMakeLists.txt are left out on purpose:
    #   nativeaot/SmokeTests/SharedLibrary: its native driver loads the library with dlopen. The WebAssembly library is
    #     driven from JavaScript (SharedLibraryDriver.mjs for WASI, SharedLibraryBrowserDriver.mjs for browser).
    #   nativeaot/CustomMainWithStubExe: a dlopen-based test, disabled in Common/dirs.proj.
    add_subdirectory(nativeaot/CustomMain)
    add_subdirectory(nativeaot/SmokeTests/HelloWasm)
    add_subdirectory(nativeaot/SmokeTests/PInvoke)
    return()
endif()

if(NOT CLR_CMAKE_TARGET_ARCH_WASM)
    set(TEST_LIB_TYPE SHARED)
    MACRO(SUBDIRLIST result curdir)
    FILE(GLOB children RELATIVE ${curdir} ${curdir}/*)
    SET(dirlist "")
    FOREACH(child ${children})
        IF(IS_DIRECTORY ${curdir}/${child})
            LIST(APPEND dirlist ${child})
        ENDIF()
    ENDFOREACH()
    SET(${result} ${dirlist})
    ENDMACRO()

    MACRO(ADDSUBDIR_REC  curdir)
        SUBDIRLIST(SUB_DIRS ${curdir})
        FOREACH(subdir ${SUB_DIRS})
            if(EXISTS "${curdir}/${subdir}/CMakeLists.txt")
            ADD_SUBDIRECTORY(${curdir}/${subdir})
            else()
            ADDSUBDIR_REC(${curdir}/${subdir})
            endif(EXISTS "${curdir}/${subdir}/CMakeLists.txt")
        ENDFOREACH()
    ENDMACRO()
    ADDSUBDIR_REC("${CMAKE_CURRENT_SOURCE_DIR}")
else()
    set(TEST_LIB_TYPE STATIC)

    # opt in into tests that make sense for WASM
    add_subdirectory(JIT/interpreter)
endif()
