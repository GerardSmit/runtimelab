project(LlvmRuntime)

# The runtime for non-WASM targets whose managed code is compiled by the LLVM backend ("TARGET_LLVM").
# It shares the codegen model with WASM: a shadow stack for GC references, no unwinding of managed
# frames, emulated exception handling. It is therefore written in pure C/C++ with no assembly code,
# and does not depend on the target architecture beyond its pointer size.

# The abstract LLVM target replaces the concrete architecture of this build.
set(LLVM_RUNTIME_DEFINITIONS TARGET_LLVM FEATURE_PORTABLE_HELPERS)
if (CLR_CMAKE_TARGET_ARCH_AMD64 OR CLR_CMAKE_TARGET_ARCH_ARM64 OR CLR_CMAKE_TARGET_ARCH_RISCV64 OR CLR_CMAKE_TARGET_ARCH_LOONGARCH64)
  list(APPEND LLVM_RUNTIME_DEFINITIONS TARGET_64BIT)
else()
  list(APPEND LLVM_RUNTIME_DEFINITIONS TARGET_32BIT FEATURE_64BIT_ALIGNMENT)
endif()

# Features that depend on unwinding managed frames, on native codegen or on the cDAC contract descriptors.
remove_definitions(
  -DFEATURE_HIJACK
  -DFEATURE_PERFTRACING
  -DFEATURE_EVENT_TRACE
  -DFEATURE_ETW
  -DFEATURE_SUSPEND_REDIRECTION
  -DFEATURE_SPECIAL_USER_MODE_APC
  -DGC_DESCRIPTOR)

# The architecture-specific headers (e. g. "AsmOffsetsCpu.h") of the LLVM targets.
include_directories(BEFORE ${NATIVEAOT_RUNTIME_DIR}/wasm)

set(LLVM_RUNTIME_SOURCES ${COMMON_RUNTIME_SOURCES})
# TODO-LLVM: the native LLVM targets are single-threaded only for now: there is no thread suspension for the GC
# and finalizers run inline at allocation sites ("FinalizerHelpers.SingleThreaded.cpp"). Supporting threads
# requires a finalizer thread and thread suspension.
list(REMOVE_ITEM LLVM_RUNTIME_SOURCES ${NATIVEAOT_RUNTIME_DIR}/FinalizerHelpers.cpp)
list(APPEND LLVM_RUNTIME_SOURCES
  ${NATIVEAOT_RUNTIME_DIR}/AsmOffsetsVerify.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/FinalizerHelpers.SingleThreaded.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/AllocFast.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/ExceptionHandling/ExceptionHandling.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/GcStress.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/PInvoke.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/StackOverflow.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/StubDispatch.cpp
  ${NATIVEAOT_RUNTIME_DIR}/wasm/WriteBarriers.cpp
)

# The GC is compiled the same way as for the full runtime, see Full/CMakeLists.txt.
add_library(Runtime.Llvm.GC.Workstation OBJECT ${GC_WKS_SVR_SOURCES})
set_target_properties(Runtime.Llvm.GC.Workstation PROPERTIES UNITY_BUILD ON UNITY_BUILD_BATCH_SIZE 0)

add_library(Runtime.Llvm STATIC ${LLVM_RUNTIME_SOURCES} $<TARGET_OBJECTS:Runtime.Llvm.GC.Workstation>)
add_library(EmulatedExceptionHandling STATIC ${NATIVEAOT_RUNTIME_DIR}/wasm/ExceptionHandling/ExceptionHandling.Emulated.cpp)
add_library(standalonegc-disabled.Llvm STATIC ${STANDALONEGC_DISABLED_SOURCES})

foreach(LLVM_RUNTIME_TARGET Runtime.Llvm Runtime.Llvm.GC.Workstation EmulatedExceptionHandling standalonegc-disabled.Llvm)
  set_target_properties(${LLVM_RUNTIME_TARGET} PROPERTIES IGNORE_DEFAULT_TARGET_ARCH TRUE)
  target_compile_definitions(${LLVM_RUNTIME_TARGET} PRIVATE ${LLVM_RUNTIME_DEFINITIONS})
  add_dependencies(${LLVM_RUNTIME_TARGET} aot_eventing_headers)
  if (MSVC)
    # The FCall macros use "__VA_OPT__".
    target_compile_options(${LLVM_RUNTIME_TARGET} PRIVATE /Zc:preprocessor)
  endif()
endforeach()
target_link_libraries(Runtime.Llvm PRIVATE aotminipal)

# Get the current list of definitions
get_compile_definitions(DEFINITIONS)
foreach(LLVM_RUNTIME_DEFINITION ${LLVM_RUNTIME_DEFINITIONS})
  list(APPEND DEFINITIONS -D${LLVM_RUNTIME_DEFINITION})
endforeach()
list(FILTER DEFINITIONS EXCLUDE REGEX "TARGET_(AMD64|ARM64|ARM|X86|RISCV64|LOONGARCH64)$")

set(ASM_OFFSETS_CSPP ${NATIVEAOT_RUNTIME_DIR}/../Runtime.Base/src/AsmOffsets.cspp)
if(WIN32)
  set(COMPILER_LANGUAGE "")
  set(PREPROCESSOR_FLAGS -EP -nologo)
else()
  set(COMPILER_LANGUAGE -x c++)
  set(PREPROCESSOR_FLAGS -E -P -C)
endif()

add_custom_command(
  # The AsmOffsets.cs is consumed later by the managed build
  TARGET Runtime.Llvm
  POST_BUILD
  COMMAND ${CMAKE_CXX_COMPILER} ${COMPILER_LANGUAGE} ${DEFINITIONS} ${PREPROCESSOR_FLAGS}
          -I"${NATIVEAOT_RUNTIME_DIR}/wasm" "${ASM_OFFSETS_CSPP}" >"${CMAKE_CURRENT_BINARY_DIR}/AsmOffsets.cs"
)

install_static_library(Runtime.Llvm aotsdk nativeaot)
install_static_library(EmulatedExceptionHandling aotsdk nativeaot)
install_static_library(standalonegc-disabled.Llvm aotsdk nativeaot)

# The bootstrapper of LLVM targets does not register the OS module with a native code manager.
add_library(bootstrapper.Llvm OBJECT ${NATIVEAOT_RUNTIME_DIR}/../Bootstrap/main.cpp)
target_compile_definitions(bootstrapper.Llvm PRIVATE TARGET_LLVM)
install_bootstrapper_object(bootstrapper.Llvm aotsdk)

add_library(bootstrapperdll.Llvm OBJECT ${NATIVEAOT_RUNTIME_DIR}/../Bootstrap/main.cpp)
target_compile_definitions(bootstrapperdll.Llvm PRIVATE TARGET_LLVM NATIVEAOT_DLL)
install_bootstrapper_object(bootstrapperdll.Llvm aotsdk)
