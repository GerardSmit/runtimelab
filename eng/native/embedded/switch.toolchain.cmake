# NAOT-LLVM: CMake toolchain for the Nintendo Switch (Horizon OS with libnx). clang compiles against the newlib, libstdc++
# and libnx headers of devkitPro for the Cortex-A57, and the LLVM tools next to clang archive. Only the configuration
# checks link programs, with the devkitA64 driver and the libnx specs, so that they see what newlib and libnx provide.

# libnx only takes whole pages as thread stack sizes, see configureembedded.cmake.
set(NAOT_EMBEDDED_STACK_SIZE_GRANULARITY 0x1000)

set(CMAKE_SYSTEM_NAME Generic)
# AArch64 selects the ARM64 model of the runtime, see configureembedded.cmake.
set(CMAKE_SYSTEM_PROCESSOR aarch64)

set(DEVKITPRO "$ENV{DEVKITPRO}")
if(DEFINED ENV{DEVKITA64})
  set(DEVKITA64 "$ENV{DEVKITA64}")
else()
  set(DEVKITA64 "${DEVKITPRO}/devkitA64")
endif()
if(NOT EXISTS "${DEVKITA64}/bin/aarch64-none-elf-gcc" OR NOT EXISTS "${DEVKITPRO}/libnx/include/switch.h")
  message(FATAL_ERROR "devkitA64 and libnx were not found. Set DEVKITPRO (and DEVKITA64) to the devkitPro installation.")
endif()

set(triple aarch64-none-elf)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

execute_process(COMMAND "${DEVKITA64}/bin/aarch64-none-elf-gcc" -dumpversion OUTPUT_VARIABLE gcc_version OUTPUT_STRIP_TRAILING_WHITESPACE)
set(sysroot "${DEVKITA64}/aarch64-none-elf")
set(cxx_include "${sysroot}/include/c++/${gcc_version}")
# The Cortex-A57 with the ABI of libnx. An application is a position independent executable that libnx relocates at
# startup, so all code is PIE, and the libraries come from devkitA64's pic multilib. Thread-locals are emulated, through
# libgcc's __emutls_get_address over libnx's pthread keys: devkitA64's gcc reads libnx's thread pointer through a
# function (-mtp=soft), which clang cannot. libnx's headers require __SWITCH__. These are the initial flags, rather than
# compile options, so that the configuration checks use them too.
set(switch_flags "--sysroot=${sysroot} -isystem ${DEVKITPRO}/libnx/include -march=armv8-a+crc+crypto -mtune=cortex-a57 -fPIE -femulated-tls -D__SWITCH__")
set(CMAKE_C_FLAGS_INIT "${switch_flags}")
set(CMAKE_CXX_FLAGS_INIT "${switch_flags} -nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/aarch64-none-elf/pic")
set(CMAKE_ASM_FLAGS_INIT "${switch_flags}")

set(link_flags "-specs=${DEVKITPRO}/libnx/switch.specs -march=armv8-a+crc+crypto -mtune=cortex-a57 -mtp=soft -fPIE -L${DEVKITPRO}/libnx/lib")
set(CMAKE_C_LINK_EXECUTABLE "${DEVKITA64}/bin/aarch64-none-elf-gcc ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lnx -lm")
set(CMAKE_CXX_LINK_EXECUTABLE "${DEVKITA64}/bin/aarch64-none-elf-g++ ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lnx -lm")

set(CMAKE_FIND_ROOT_PATH "${sysroot}" "${DEVKITPRO}/libnx")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)

# Its pthreads wait on the clock that pthread_condattr_setclock sets, so the runtime's conditions use CLOCK_MONOTONIC. The
# answers that all the embedded platforms share are in tryrun.embedded.cmake.
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 1 CACHE INTERNAL "")
# libnx's sysctlbyname asks the BSD socket service, which blocks until the application initializes sockets, and knows
# nothing about the CPU. minipal then reports the baseline ARM64 features.
set(HAVE_SYSCTLBYNAME 0 CACHE INTERNAL "")
