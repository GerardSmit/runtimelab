# NAOT-LLVM: CMake toolchain for Horizon (Nintendo 3DS). clang compiles against the newlib, libstdc++ and
# libctru headers of devkitPro, and the LLVM tools next to clang archive. Only the configuration checks link
# programs, with the devkitARM driver and the 3dsx specs, so that they see what newlib and libctru provide.

set(CMAKE_SYSTEM_NAME Generic)
set(CMAKE_SYSTEM_PROCESSOR armv6k)

set(DEVKITPRO "$ENV{DEVKITPRO}")
if(DEFINED ENV{DEVKITARM})
  set(DEVKITARM "$ENV{DEVKITARM}")
else()
  set(DEVKITARM "${DEVKITPRO}/devkitARM")
endif()
if(NOT EXISTS "${DEVKITARM}/bin/arm-none-eabi-gcc" OR NOT EXISTS "${DEVKITPRO}/libctru/include/3ds.h")
  message(FATAL_ERROR "devkitARM and libctru were not found. Set DEVKITPRO (and DEVKITARM) to the devkitPro installation.")
endif()

set(triple armv6k-none-eabihf)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

execute_process(COMMAND "${DEVKITARM}/bin/arm-none-eabi-gcc" -dumpversion OUTPUT_VARIABLE gcc_version OUTPUT_STRIP_TRAILING_WHITESPACE)
set(sysroot "${DEVKITARM}/arm-none-eabi")
set(cxx_include "${sysroot}/include/c++/${gcc_version}")
# The ARM11 MPCore (ARMv6K, VFPv2) with the ABI of libctru: ARM code, hard float and a thread pointer read
# through __aeabi_read_tp. libctru's headers require __3DS__. These are the initial flags, rather than
# compile options, so that the configuration checks use them too.
set(horizon_flags "--sysroot=${sysroot} -isystem ${DEVKITPRO}/libctru/include -marm -mcpu=mpcore -mfpu=vfp2 -mfloat-abi=hard -mtp=soft -D__3DS__")
set(CMAKE_C_FLAGS_INIT "${horizon_flags}")
set(CMAKE_CXX_FLAGS_INIT "${horizon_flags} -nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/arm-none-eabi/armv6k/fpu")
set(CMAKE_ASM_FLAGS_INIT "${horizon_flags}")

set(link_flags "-specs=3dsx.specs -march=armv6k -mtune=mpcore -mfloat-abi=hard -mtp=soft -L${DEVKITPRO}/libctru/lib")
set(CMAKE_C_LINK_EXECUTABLE "${DEVKITARM}/bin/arm-none-eabi-gcc ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lctru -lm")
set(CMAKE_CXX_LINK_EXECUTABLE "${DEVKITARM}/bin/arm-none-eabi-g++ ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lctru -lm")

set(CMAKE_FIND_ROOT_PATH "${sysroot}" "${DEVKITPRO}/libctru")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)

# Its pthreads wait on the clock that pthread_condattr_setclock sets, so the runtime's conditions use CLOCK_MONOTONIC. The
# answers that all the embedded platforms share are in tryrun.embedded.cmake.
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 1 CACHE INTERNAL "")
set(HAVE_SOCKETS 1 CACHE INTERNAL "")
