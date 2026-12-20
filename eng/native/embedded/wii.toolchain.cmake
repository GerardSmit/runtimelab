# NAOT-LLVM: CMake toolchain for the Wii. clang compiles against the newlib, libstdc++ and libogc headers of
# devkitPro for the Broadway (PowerPC 750, big-endian EABI), and the LLVM tools next to clang archive. Only the
# configuration checks link programs, with the devkitPPC driver and the Wii specs, so that they see what newlib
# and libogc provide.

# The GC window is memory that the runtime takes at startup, see configureembedded.cmake.
set(NAOT_EMBEDDED_SMALL_GC_SEGMENTS 1)
if(NOT NAOT_LIBOGC_GAMECUBE)
    include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
    naot_embedded_gc_defaults(2048 1024 1024 2048 16384)
endif()

set(CMAKE_SYSTEM_NAME Generic)
set(CMAKE_SYSTEM_PROCESSOR powerpc)

set(DEVKITPRO "$ENV{DEVKITPRO}")
if(DEFINED ENV{DEVKITPPC})
  set(DEVKITPPC "$ENV{DEVKITPPC}")
else()
  set(DEVKITPPC "${DEVKITPRO}/devkitPPC")
endif()
if(NOT EXISTS "${DEVKITPPC}/bin/powerpc-eabi-gcc" OR NOT EXISTS "${DEVKITPRO}/libogc/include/ogc/system.h")
  message(FATAL_ERROR "devkitPPC and libogc were not found. Set DEVKITPRO (and DEVKITPPC) to the devkitPro installation.")
endif()

set(triple powerpc-unknown-eabi)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

execute_process(COMMAND "${DEVKITPPC}/bin/powerpc-eabi-gcc" -dumpversion OUTPUT_VARIABLE gcc_version OUTPUT_STRIP_TRAILING_WHITESPACE)
set(sysroot "${DEVKITPPC}/powerpc-eabi")
set(cxx_include "${sysroot}/include/c++/${gcc_version}")
# Broadway with hard float and the ABI of libogc. r2 is the small data base of the EABI, so the compiler cannot
# use it for native thread-local storage: TLS is emulated, through the runtime's __emutls_get_address (see
# PalWii.cpp). libogc's headers require GEKKO, HW_RVL and __wii__, which gcc's -mrvl defines. These are the
# initial flags, rather than compile options, so that the configuration checks use them too.
if(NAOT_LIBOGC_GAMECUBE)
  set(ogc_defines "-DHW_DOL -D__gamecube__")
  set(ogc_link "-specs=${DEVKITPRO}/libogc/share/ogc.specs -mogc")
  set(ogc_lib cube)
else()
  set(ogc_defines "-DHW_RVL -D__wii__")
  set(ogc_link "-specs=${DEVKITPRO}/libogc/share/rvl.specs -mrvl")
  set(ogc_lib wii)
endif()
set(wii_flags "--sysroot=${sysroot} -isystem ${DEVKITPRO}/libogc/include -mcpu=750 -mhard-float -femulated-tls -DGEKKO ${ogc_defines}")
# libogc's linker script keeps only .ctors, so static constructors must not go to .init_array. The driver ignores
# -fno-use-init-array for this target, so it goes to the compiler itself.
set(ctor_flags "-Xclang -fno-use-init-array")
set(CMAKE_C_FLAGS_INIT "${wii_flags} ${ctor_flags}")
set(CMAKE_CXX_FLAGS_INIT "${wii_flags} ${ctor_flags} -nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/powerpc-eabi")
set(CMAKE_ASM_FLAGS_INIT "${wii_flags}")

set(link_flags "${ogc_link} -mcpu=750 -meabi -mhard-float -L${DEVKITPRO}/libogc/lib/${ogc_lib}")
set(CMAKE_C_LINK_EXECUTABLE "${DEVKITPPC}/bin/powerpc-eabi-gcc ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -logc -lm")
set(CMAKE_CXX_LINK_EXECUTABLE "${DEVKITPPC}/bin/powerpc-eabi-g++ ${link_flags} <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES> -logc -lm")

set(CMAKE_FIND_ROOT_PATH "${sysroot}" "${DEVKITPRO}/libogc")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)

# Its pthreads wait on the clock that pthread_condattr_setclock sets, so the runtime's conditions use CLOCK_MONOTONIC. The
# answers that all the embedded platforms share are in tryrun.embedded.cmake.
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 1 CACHE INTERNAL "")
