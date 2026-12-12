# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# The opt-in mark-and-sweep collector for single-threaded wasm32. It is not
# part of the runtime library: an app built with WasmGCMarkSweep=true links
# one of these objects, whose CreateGCHeap replaces the runtime's weak one.
# On WASI, libWasmGCSimd.o is the same collector with the Wasm SIMD scans.
# The browser runtime is always built with SIMD, so it needs only one object.
if(CMAKE_SIZEOF_VOID_P EQUAL 4)
    add_library(WasmGC OBJECT ${CMAKE_CURRENT_LIST_DIR}/wasmgc.cpp)
    add_dependencies(nativeaot WasmGC)
    install(FILES $<TARGET_OBJECTS:WasmGC> DESTINATION aotsdk COMPONENT nativeaot RENAME libWasmGC.o)
    if(NOT CLR_CMAKE_TARGET_BROWSER)
        add_library(WasmGCSimd OBJECT ${CMAKE_CURRENT_LIST_DIR}/wasmgc.cpp)
        target_compile_options(WasmGCSimd PRIVATE -msimd128)
        add_dependencies(nativeaot WasmGCSimd)
        install(FILES $<TARGET_OBJECTS:WasmGCSimd> DESTINATION aotsdk COMPONENT nativeaot RENAME libWasmGCSimd.o)
    endif()
endif()
