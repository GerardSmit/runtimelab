# TLS for SslStream: Mbed TLS (Apache-2.0, see THIRD-PARTY-NOTICES.TXT). 4.1 is a branch with security fixes until
# March 2029. Take a new release of it when there is one.
include(FetchContent)
# SOURCE_SUBDIR names a directory that does not exist, so that FetchContent does not run the build files of Mbed TLS.
FetchContent_Declare(mbedtls
  URL https://github.com/Mbed-TLS/mbedtls/releases/download/mbedtls-4.1.2/mbedtls-4.1.2.tar.bz2
  URL_HASH SHA256=392215e5e4846df04e2f4c4516079303bd73edde837d8f3e68fb4d4d7ddf0126
  SOURCE_SUBDIR none)
FetchContent_MakeAvailable(mbedtls)

set(crypto_dir ${mbedtls_SOURCE_DIR}/tf-psa-crypto)
file(GLOB mbedtls_sources
  ${mbedtls_SOURCE_DIR}/library/*.c
  ${crypto_dir}/core/*.c
  ${crypto_dir}/drivers/builtin/src/*.c
  ${crypto_dir}/extras/*.c
  ${crypto_dir}/platform/*.c
  ${crypto_dir}/utilities/*.c)
# An archive of objects: a program that has no TLS takes none of them.
add_library(System.Native.Tls OBJECT pal_tls.c ${mbedtls_sources})
target_include_directories(System.Native.Tls PRIVATE
  ${CLR_SRC_NATIVE_DIR}/libs/Common
  ${mbedtls_SOURCE_DIR}/include
  ${mbedtls_SOURCE_DIR}/library
  ${crypto_dir}/include
  ${crypto_dir}/core
  ${crypto_dir}/dispatch
  ${crypto_dir}/drivers/builtin/include
  ${crypto_dir}/drivers/builtin/src
  ${crypto_dir}/extras
  ${crypto_dir}/platform
  ${crypto_dir}/utilities)
target_compile_definitions(System.Native.Tls PRIVATE
  "MBEDTLS_CONFIG_FILE=\"${CMAKE_CURRENT_LIST_DIR}/mbedtls_config.h\""
  "TF_PSA_CRYPTO_CONFIG_FILE=\"${CMAKE_CURRENT_LIST_DIR}/crypto_config.h\"")
target_compile_options(System.Native.Tls PRIVATE -w)
target_sources(System.Native PRIVATE $<TARGET_OBJECTS:System.Native.Tls>)
# The license goes along with the library.
install(FILES ${mbedtls_SOURCE_DIR}/LICENSE DESTINATION aotsdk/licenses RENAME mbedtls.txt COMPONENT nativeaot)
