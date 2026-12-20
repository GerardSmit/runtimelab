project(PortableRuntime)

# Portable version of the runtime is designed to be used with WASM.
# It should be written in pure C/C++, with no assembly code.

add_definitions(-DFEATURE_PORTABLE_HELPERS)

add_subdirectory(${CLR_SRC_NATIVE_DIR}/minipal minipal)
# The GC is compiled the same way as for the full runtime, see Full/CMakeLists.txt.
add_library(PortableRuntime.GC.Workstation OBJECT ${GC_WKS_SVR_SOURCES})
set_target_properties(PortableRuntime.GC.Workstation PROPERTIES UNITY_BUILD ON UNITY_BUILD_BATCH_SIZE 0)

# NAOT-LLVM: the opt-in collector for single-threaded wasm32, built with the same settings as the GC.
if (CLR_CMAKE_TARGET_ARCH_WASM AND NOT CMAKE_USE_PTHREADS)
  include(${NATIVEAOT_RUNTIME_DIR}/${GC_DIR}/wasm/wasmgc.cmake)
endif()

# NAOT-LLVM: AsmOffsetsVerify.cpp validates the offsets in "Llvm/AsmOffsetsCpu.h" against the C++ layouts.
set(PORTABLE_RUNTIME_ALL_SOURCES
    ${COMMON_RUNTIME_SOURCES}
    ${PORTABLE_RUNTIME_SOURCES}
    ${NATIVEAOT_RUNTIME_DIR}/AsmOffsetsVerify.cpp)
add_library(PortableRuntime STATIC ${PORTABLE_RUNTIME_ALL_SOURCES} $<TARGET_OBJECTS:PortableRuntime.GC.Workstation>)

# NAOT-LLVM: Keep SIMD code generation for the browser runtime when the application enables it.
if (CLR_CMAKE_TARGET_BROWSER)
    add_library(PortableRuntimeSimd.GC.Workstation OBJECT ${GC_WKS_SVR_SOURCES})
    set_target_properties(PortableRuntimeSimd.GC.Workstation PROPERTIES UNITY_BUILD ON UNITY_BUILD_BATCH_SIZE 0)
    target_compile_options(PortableRuntimeSimd.GC.Workstation PRIVATE -msimd128)
    add_library(PortableRuntimeSimd STATIC ${PORTABLE_RUNTIME_ALL_SOURCES} $<TARGET_OBJECTS:PortableRuntimeSimd.GC.Workstation>)
    target_compile_options(PortableRuntimeSimd PRIVATE -msimd128)
    install_static_library(PortableRuntimeSimd aotsdk nativeaot)
endif()

add_library(standalonegc-disabled STATIC ${STANDALONEGC_DISABLED_SOURCES})

if (NOT CLR_CMAKE_TARGET_ARCH_WASM)
  add_library(standalonegc-enabled STATIC ${STANDALONEGC_ENABLED_SOURCES})
endif()

# Get the current list of definitions
get_compile_definitions(DEFINITIONS)
set(ASM_OFFSETS_CSPP ${NATIVEAOT_RUNTIME_DIR}/../Runtime.Base/src/AsmOffsets.cspp)

if(WIN32)
    set(COMPILER_LANGUAGE "")
    set(PREPROCESSOR_FLAGS -EP -nologo)
    set(ASM_OFFSETS_CPP ${NATIVEAOT_RUNTIME_DIR}/windows/AsmOffsets.cpp)

    set_target_properties(aotminipal PROPERTIES
        COMPILE_PDB_NAME "aotminipal"
        COMPILE_PDB_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/$<CONFIG>")
else()
    set(COMPILER_LANGUAGE -x c++)
    set(PREPROCESSOR_FLAGS -E -P -C) # include license for code cop
    set(ASM_OFFSETS_CPP ${NATIVEAOT_RUNTIME_DIR}/unix/AsmOffsets.cpp)
endif()

add_custom_command(
   # The AsmOffsetsPortable.cs is consumed later by the managed build
   TARGET PortableRuntime
   COMMAND ${CMAKE_CXX_COMPILER} ${COMPILER_LANGUAGE} ${DEFINITIONS} ${PREPROCESSOR_FLAGS} -I"${NATIVEAOT_RUNTIME_DIR}/Llvm" "${ASM_OFFSETS_CSPP}" >"${CMAKE_CURRENT_BINARY_DIR}/AsmOffsetsPortable.cs"
   DEPENDS "${NATIVEAOT_RUNTIME_DIR}/AsmOffsets.cpp" "${NATIVEAOT_RUNTIME_DIR}/AsmOffsets.h"
)

install_static_library(PortableRuntime aotsdk nativeaot)
install_static_library(standalonegc-disabled aotsdk nativeaot)
install_static_library(aotminipal aotsdk nativeaot)