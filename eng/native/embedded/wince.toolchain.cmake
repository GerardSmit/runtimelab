# Windows CE on ARM (Pocket PC and Windows Mobile). Builds with clang and the newlib of the arm-none-eabi toolchain of
# Debian and Ubuntu (packages libnewlib-arm-none-eabi and libstdc++-arm-none-eabi-dev), whose default variant is for
# ARMv4T without an FPU, like Windows CE. eng/embedded/wince/sdk adds what newlib lacks and makes the PE file.
set(NAOT_EMBEDDED_SMALL_GC_SEGMENTS 1)
include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
# The window is only reserved. Windows CE places a reservation of 2 MB or more outside the 32 MB of a process.
naot_embedded_gc_defaults(1024 512 512 1024 32768)

set(CMAKE_SYSTEM_NAME Generic)
set(CMAKE_SYSTEM_PROCESSOR armv4t)

set(triple armv4t-none-eabi)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

set(WINCE_NEWLIB "$ENV{WINCE_NEWLIB}")
if(WINCE_NEWLIB STREQUAL "")
  set(WINCE_NEWLIB /usr/lib/arm-none-eabi)
endif()
file(GLOB cxx_include /usr/include/newlib/c++/*)
if(NOT EXISTS "${WINCE_NEWLIB}/include/pthread.h" OR NOT cxx_include)
  message(FATAL_ERROR "newlib was not found. Install libnewlib-arm-none-eabi and libstdc++-arm-none-eabi-dev, or set WINCE_NEWLIB.")
endif()

set(wince_defines "-D_POSIX_THREADS -D_UNIX98_THREAD_MUTEX_ATTRIBUTES -D_POSIX_TIMERS -D_POSIX_MONOTONIC_CLOCK=200112L -D_POSIX_CLOCK_SELECTION=200112L")
set(wince_flags "-isystem ${CMAKE_CURRENT_LIST_DIR}/../../embedded/wince/sdk/include -isystem ${WINCE_NEWLIB}/include -marm -mcpu=arm920t -mfloat-abi=soft -mtp=soft -mno-unaligned-access -Wno-atomic-alignment ${wince_defines}")
set(CMAKE_C_FLAGS_INIT "${wince_flags}")
set(CMAKE_CXX_FLAGS_INIT "-nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/arm-none-eabi ${wince_flags}")
set(CMAKE_ASM_FLAGS_INIT "${wince_flags}")

# eng/embedded/wince/env.sh builds this directory before the configuration.
set(WINCE_SDK "$ENV{WINCE_SDK}")
find_program(WINCE_LLD NAMES ld.lld ld.lld-22 HINTS "$ENV{LLVM_BIN}" REQUIRED)
set(wince_link "${WINCE_LLD} -T ${WINCE_SDK}/wince.ld -L${WINCE_SDK} -z norelro --gc-sections ${WINCE_SDK}/pe-header.o <OBJECTS> -o <TARGET> ${WINCE_SDK}/libwince.a <LINK_LIBRARIES> --start-group ${WINCE_SDK}/libc.a ${WINCE_SDK}/libm.a ${WINCE_SDK}/libgcc.a --end-group")
set(CMAKE_C_LINK_EXECUTABLE "${wince_link}")
set(CMAKE_CXX_LINK_EXECUTABLE "${wince_link}")
set(CMAKE_FIND_ROOT_PATH "${WINCE_NEWLIB}")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 1 CACHE INTERNAL "")
set(HAVE_SOCKETS 1 CACHE INTERNAL "")
set(HAVE_TLS 1 CACHE INTERNAL "")
