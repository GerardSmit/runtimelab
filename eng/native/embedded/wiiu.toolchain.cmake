# Wii U Espresso, using devkitPPC and WUT.
set(NAOT_EMBEDDED_SMALL_GC_SEGMENTS 1)
include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
naot_embedded_gc_defaults(2048 1024 1024 2048 131072)
set(NAOT_EMBEDDED_GC_DIR wii)

set(CMAKE_SYSTEM_NAME Generic)
set(CMAKE_SYSTEM_PROCESSOR powerpc)

set(DEVKITPRO "$ENV{DEVKITPRO}")
if(DEFINED ENV{DEVKITPPC})
  set(DEVKITPPC "$ENV{DEVKITPPC}")
else()
  set(DEVKITPPC "${DEVKITPRO}/devkitPPC")
endif()
if(NOT EXISTS "${DEVKITPPC}/bin/powerpc-eabi-gcc" OR NOT EXISTS "${DEVKITPRO}/wut/include/wut.h")
  message(FATAL_ERROR "devkitPPC and WUT were not found. Set DEVKITPRO (and DEVKITPPC) to the devkitPro installation.")
endif()

set(triple powerpc-unknown-eabi)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

execute_process(COMMAND "${DEVKITPPC}/bin/powerpc-eabi-gcc" -dumpversion OUTPUT_VARIABLE gcc_version OUTPUT_STRIP_TRAILING_WHITESPACE)
set(sysroot "${DEVKITPPC}/powerpc-eabi")
set(cxx_include "${sysroot}/include/c++/${gcc_version}")
# TODO-LLVM: -mno-crbits keeps "crnand" out of the runtime, which Cemu 2.6 does not implement (the compiler leaves it
# out of managed code for the same reason); remove once Cemu has the instruction. See issue #884.
set(wiiu_flags "--sysroot=${sysroot} -isystem ${DEVKITPRO}/wut/include -mcpu=750 -mhard-float -mno-crbits -femulated-tls -DESPRESSO")
set(CMAKE_C_FLAGS_INIT "${wiiu_flags}")
set(CMAKE_CXX_FLAGS_INIT "${wiiu_flags} -nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/powerpc-eabi")
set(CMAKE_ASM_FLAGS_INIT "${wiiu_flags}")

set(link_flags "-specs=${DEVKITPRO}/wut/share/wut.specs -mcpu=750 -meabi -mhard-float -L${DEVKITPRO}/wut/lib")
set(CMAKE_C_LINK_EXECUTABLE "${DEVKITPPC}/bin/powerpc-eabi-gcc ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lwut -lm")
set(CMAKE_CXX_LINK_EXECUTABLE "${DEVKITPPC}/bin/powerpc-eabi-g++ ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -lwut -lm")

set(CMAKE_FIND_ROOT_PATH "${sysroot}" "${DEVKITPRO}/wut")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
set(HAVE_SOCKETS 1 CACHE INTERNAL "")
