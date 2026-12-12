# ThunksMapping emits the native ABI stubs. Apple maps templates from Runtime.AsmHelpers instead.
add_library(Runtime.Llvm.Thunks OBJECT ${NATIVEAOT_RUNTIME_DIR}/ThunksMapping.cpp)
if(NOT CLR_CMAKE_TARGET_APPLE)
  target_compile_definitions(Runtime.Llvm.Thunks PRIVATE FEATURE_RX_THUNKS)
endif()
add_dependencies(Runtime.Llvm.Thunks aot_eventing_headers)
if(CLR_CMAKE_TARGET_WIN32)
  add_dependencies(Runtime.Llvm.Thunks aot_etw_headers)
endif()
