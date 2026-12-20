# NAOT-LLVM: CMake toolchain for the PSP. pspdev's libraries use Sony's EABI, which neither clang nor the
# managed code speak, so the runtime builds against the o32 sysroot in PSP_O32: pspdev's newlib, pthread-embedded
# and pspsdk rebuilt by clang for the o32 ABI, with shims at the kernel imports. Its psp-o32-clang wrappers set
# the CPU and ABI flags and the ExpandI64Shifts pass plugin, and assemble with pspdev's assembler, which knows
# the Allegrex instructions. C++ uses the libstdc++ headers of pspdev; the runtime needs no part of libstdc++
# that is not in them. Only the configuration checks link programs, with psp-o32-link.
#
# TODO-LLVM: the ExpandI64Shifts plugin works around LLVM's MIPS backend, which lowers 64-bit shifts by a variable
# amount with unmasked 32-bit shifts that the optimizer may fold to zero (see eng/embedded/psp/ExpandI64Shifts.cpp).
# Drop it from the wrappers and the SDK once LLVM is fixed.

# The GC window is memory that the runtime takes at startup, see configureembedded.cmake.
set(NAOT_EMBEDDED_SMALL_GC_SEGMENTS 1)
include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
naot_embedded_gc_defaults(2048 1024 1024 2048 8192)

set(CMAKE_SYSTEM_NAME Generic)
set(CMAKE_SYSTEM_PROCESSOR mipsel)

set(PSPDEV "$ENV{PSPDEV}")
set(PSP_O32 "$ENV{PSP_O32}")
if(NOT EXISTS "${PSPDEV}/bin/psp-gcc")
  message(FATAL_ERROR "pspdev was not found. Set PSPDEV to its installation.")
endif()
if(NOT EXISTS "${PSP_O32}/bin/psp-o32-clang" OR NOT EXISTS "${PSP_O32}/psp/sdk/include/pspkernel.h")
  message(FATAL_ERROR "The o32 sysroot was not found. Set PSP_O32 to it.")
endif()

set(CMAKE_C_COMPILER "${PSP_O32}/bin/psp-o32-clang")
set(CMAKE_CXX_COMPILER "${PSP_O32}/bin/psp-o32-clang++")
set(CMAKE_ASM_COMPILER "${PSP_O32}/bin/psp-o32-clang")

execute_process(COMMAND "${PSPDEV}/bin/psp-gcc" -dumpversion OUTPUT_VARIABLE gcc_version OUTPUT_STRIP_TRAILING_WHITESPACE)
set(cxx_include "${PSPDEV}/psp/include/c++/${gcc_version}")
set(psp_flags "-isystem ${PSP_O32}/psp/sdk/include")
set(CMAKE_C_FLAGS_INIT "${psp_flags}")
set(CMAKE_CXX_FLAGS_INIT "${psp_flags} -nostdinc++ -isystem ${cxx_include} -isystem ${cxx_include}/psp")
set(CMAKE_ASM_FLAGS_INIT "${psp_flags}")

set(CMAKE_C_LINK_EXECUTABLE "${PSP_O32}/bin/psp-o32-link <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES>")
set(CMAKE_CXX_LINK_EXECUTABLE "${PSP_O32}/bin/psp-o32-link <LINK_FLAGS> <OBJECTS> -o <TARGET> <LINK_LIBRARIES>")

set(CMAKE_FIND_ROOT_PATH "${PSP_O32}/psp")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)

# pthread-embedded has pthread_condattr_setclock, but it takes the deadlines of condition variables on CLOCK_REALTIME
# whatever clock the condition has. The runtime and System.Native therefore wait on CLOCK_REALTIME, as they do where
# the function is missing. The answers that all the embedded platforms share are in tryrun.embedded.cmake.
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 0 CACHE INTERNAL "")
