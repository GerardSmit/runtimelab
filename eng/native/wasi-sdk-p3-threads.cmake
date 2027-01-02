# NAOT-LLVM: CMake toolchain for a WASI build with the cooperative threads of the component model (WasmEnableThreads with
# WasiVersion=p3). Only one of them runs at a time, so the memory is not shared and the code needs no atomics, but each has
# its own stack pointer and base of thread-local storage, which this target gets with calls instead of from globals.

include("$ENV{WASI_SDK_PATH}/share/cmake/wasi-sdk-p3.cmake")
