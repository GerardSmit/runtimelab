# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# The opt-in mark-and-sweep collector for single-threaded wasm32. It is not
# part of the runtime library: an app built with WasmGCMarkSweep=true links
# one of these objects, whose CreateGCHeap replaces the runtime's weak one.
# On WASI, libWasmGCSimd.o is the same collector with the Wasm SIMD scans.
# The browser runtime is always built with SIMD, so it needs only one object.
if(CLR_CMAKE_WASM_GC_BACKGROUND_WORKER)
    if(NOT CLR_CMAKE_TARGET_WASI OR NOT CMAKE_SIZEOF_VOID_P EQUAL 4)
        message(FATAL_ERROR "The Wasm GC worker requires a wasm32 WASI runtime.")
    endif()
    foreach(target WasmGCWorker WasmGCWorkerSimd WasmGCWorkerHelper)
        add_library(${target} OBJECT ${CMAKE_CURRENT_LIST_DIR}/wasmgc.cpp)
        target_compile_definitions(${target} PRIVATE WASM_GC_BACKGROUND=1)
    endforeach()
    target_compile_options(WasmGCWorkerSimd PRIVATE -msimd128)
    # Link only the two freestanding worker operations. Never instantiate
    # another copy of the runtime or its data segments in the shared heap.
    target_compile_definitions(WasmGCWorkerHelper PRIVATE WASM_GC_HELPER=1 NDEBUG)
    target_compile_options(WasmGCWorkerHelper PRIVATE -O3 -ffunction-sections -fdata-sections)
    get_filename_component(wasi_bin "${CMAKE_CXX_COMPILER}" DIRECTORY)
    find_program(WASM_GC_LINKER wasm-ld HINTS "${wasi_bin}" NO_CMAKE_FIND_ROOT_PATH REQUIRED)
    set(worker_module "${CMAKE_CURRENT_BINARY_DIR}/WasmGCWorker.wasm")
    add_custom_command(OUTPUT "${worker_module}"
        COMMAND "${WASM_GC_LINKER}" $<TARGET_OBJECTS:WasmGCWorkerHelper>
            --no-entry --import-memory --max-memory=4294967296 --shared-memory
            --export=__stack_pointer --export=WasmGCProcess -z stack-size=0
            --strip-all -o "${worker_module}"
        DEPENDS WasmGCWorkerHelper $<TARGET_OBJECTS:WasmGCWorkerHelper>
        VERBATIM)
    add_custom_target(WasmGCWorkerModule DEPENDS "${worker_module}")
    add_dependencies(nativeaot WasmGCWorker WasmGCWorkerSimd WasmGCWorkerModule)
    install(FILES $<TARGET_OBJECTS:WasmGCWorker> DESTINATION aotsdk COMPONENT nativeaot RENAME libWasmGCWorker.o)
    install(FILES $<TARGET_OBJECTS:WasmGCWorkerSimd> DESTINATION aotsdk COMPONENT nativeaot RENAME libWasmGCWorkerSimd.o)
    install(FILES "${worker_module}" "${CMAKE_CURRENT_LIST_DIR}/WasmGCWorker.mjs" DESTINATION aotsdk COMPONENT nativeaot)
elseif(CMAKE_SIZEOF_VOID_P EQUAL 4)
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
