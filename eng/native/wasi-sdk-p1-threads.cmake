# TODO-LLVM: replaces the WASI SDK's own threads toolchain, which uses a deprecated triple; remove once the WASI SDK threads
# toolchain is usable, or WASI has a supported threads model. See issue #411.
# NAOT-LLVM: CMake toolchain for a threaded WASI build (WasmEnableThreads): wasi-threads over shared memory.
# The WASI SDK's own "wasi-sdk-pthread.cmake" uses the deprecated "wasm32-wasi-threads" triple, which fails
# every compile under -Werror, so this uses its preview 1 toolchain with the current triple instead.

include("$ENV{WASI_SDK_PATH}/share/cmake/wasi-sdk-p1.cmake")

set(triple wasm32-wasip1-threads)
set(CMAKE_C_COMPILER_TARGET ${triple})
set(CMAKE_CXX_COMPILER_TARGET ${triple})
set(CMAKE_ASM_COMPILER_TARGET ${triple})

set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} -pthread")
set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} -pthread")
# wasi-threads instantiates the module once per thread over the same memory, so the memory is imported
# (and exported, which WASI requires).
set(CMAKE_EXE_LINKER_FLAGS "${CMAKE_EXE_LINKER_FLAGS} -Wl,--import-memory -Wl,--export-memory")
