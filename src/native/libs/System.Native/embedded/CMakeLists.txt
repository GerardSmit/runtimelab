# NAOT-LLVM: built by src/coreclr for the embedded platforms, where the full System.Native does not build.
add_library(System.Native STATIC pal_console.c pal_embedded.c pal_io.c ../pal_string.c)
# pal_string.c includes the results of the configuration of the full System.Native, but uses none.
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/pal_config.h" "")
# The services of a console on its own SDK.
if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/pal_${CLR_CMAKE_TARGET_OS}.c")
  target_sources(System.Native PRIVATE pal_${CLR_CMAKE_TARGET_OS}.c)
endif()
# The platform has BSD sockets. The managed libraries for them need more of the other services.
if(HAVE_SOCKETS)
  target_sources(System.Native PRIVATE pal_files.c pal_networking.c)
  if(NOT CLR_CMAKE_TARGET_OS STREQUAL wince)
    target_sources(System.Native PRIVATE pal_library.c)
  endif()
  if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/pal_networking_${CLR_CMAKE_TARGET_OS}.h")
    set_source_files_properties(pal_networking.c PROPERTIES COMPILE_DEFINITIONS "PLATFORM_HEADER=\"pal_networking_${CLR_CMAKE_TARGET_OS}.h\"")
  endif()
endif()
# The same as EMBEDDED_TLS in the env.sh of the platform.
if(HAVE_TLS)
  include(mbedtls/mbedtls.cmake)
endif()
target_include_directories(System.Native PRIVATE
  ${CMAKE_CURRENT_BINARY_DIR}
  ${CLR_SRC_NATIVE_DIR}/libs/Common
  ${CLR_SRC_NATIVE_DIR}/libs/System.Native
  ${CLR_DIR}/gc/embedded)
# The clock of the conditions: see HAVE_PTHREAD_CONDATTR_SETCLOCK in the toolchain file of the platform.
target_compile_definitions(System.Native PRIVATE HAVE_PTHREAD_CONDATTR_SETCLOCK=$<BOOL:${HAVE_PTHREAD_CONDATTR_SETCLOCK}>)
install_static_library(System.Native aotsdk nativeaot)
