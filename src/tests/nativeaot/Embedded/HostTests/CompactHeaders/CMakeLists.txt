# The GC sample provides the execution engine and handle table. Use the
# embedded memory window and workstation collector on a 32-bit Linux host.
cmake_minimum_required(VERSION 3.20)
project(CompactHeaders C CXX)
set(CMAKE_CXX_STANDARD 17)
set(gc "${CMAKE_CURRENT_SOURCE_DIR}/../../../../../coreclr/gc")
set(native "${gc}/../../native")
set(HAVE_PTHREAD_CONDATTR_SETCLOCK 1)
set(HAVE_SYS_TIME_H 1)
configure_file("${gc}/unix/config.gc.h.in" config.gc.h)

add_compile_options(-m32 -fms-extensions)
add_link_options(-m32)
add_compile_definitions(TARGET_UNIX HOST_UNIX TARGET_LINUX HOST_LINUX TARGET_X86 HOST_X86
    FEATURE_SMALL_GC_SEGMENTS FEATURE_64BIT_ALIGNMENT VERIFY_HEAP)
option(EMBEDDED_HEADER_BENCHMARK "Benchmark the embedded GC instead of running the stress test" OFF)
option(NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS "Omit the sync word" ON)
if(EMBEDDED_HEADER_BENCHMARK)
    add_compile_definitions(EMBEDDED_HEADER_BENCHMARK)
else()
    add_compile_options(-UNDEBUG)
endif()
if(NOT EMBEDDED_HEADER_BENCHMARK AND NOT NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS)
    message(FATAL_ERROR "The compact header stress test requires compact headers")
endif()
if(NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS)
    add_compile_definitions(FEATURE_COMPACT_OBJECT_HEADERS)
endif()
include_directories(. "${CMAKE_CURRENT_BINARY_DIR}" "${gc}/sample" "${gc}" "${gc}/env" "${gc}/../inc" "${native}")

set(collector gc.cpp init.cpp no_gc.cpp finalization.cpp dynamic_tuning.cpp region_free_list.cpp
    region_allocator.cpp memory.cpp sweep.cpp collect.cpp diagnostics.cpp dynamic_heap_count.cpp
    card_table.cpp relocate_compact.cpp mark_phase.cpp background.cpp interface.cpp allocation.cpp
    plan_phase.cpp regions_segments.cpp gcee.cpp)
list(TRANSFORM collector PREPEND "${gc}/")
add_library(workstation OBJECT ${collector})
set_target_properties(workstation PROPERTIES UNITY_BUILD ON UNITY_BUILD_BATCH_SIZE 0)

set(sources sample/GCSample.cpp sample/gcenv.ee.cpp gceventstatus.cpp gcconfig.cpp gccommon.cpp
    gchandletable.cpp gcscan.cpp gcload.cpp handletable.cpp handletablecache.cpp handletablecore.cpp
    handletablescan.cpp objecthandle.cpp softwarewritewatch.cpp embedded/gcenv.embedded.cpp
    embedded/embeddedwindow.cpp unix/events.cpp)
list(TRANSFORM sources PREPEND "${gc}/")
add_executable(compactheaders ${sources} platform.cpp "${native}/minipal/mutex.c")
target_link_libraries(compactheaders PRIVATE workstation pthread atomic)
if(NOT EMBEDDED_HEADER_BENCHMARK)
    enable_testing()
    add_test(NAME compactheaders COMMAND compactheaders)
    foreach(mib IN ITEMS 2 4 6 8 16)
        add_test(NAME compactheaders-${mib}m COMMAND compactheaders)
        set_tests_properties(compactheaders-${mib}m PROPERTIES ENVIRONMENT "HEADER_WINDOW_MIB=${mib}")
    endforeach()
endif()
