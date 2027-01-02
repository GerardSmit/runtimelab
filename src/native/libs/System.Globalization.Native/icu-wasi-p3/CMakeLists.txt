# NAOT-LLVM: builds the ICU libraries for WASI preview 3 with threads (WasmEnableThreads with WasiVersion=p3).
#
# TODO-LLVM: the ICU package has libraries for preview 2 and for wasi-threads, whose threads keep the stack pointer in a
# global. wasm-ld does not link them with the cooperative threads of preview 3; remove once the package has libraries for
# wasm32-wasip3. See issue #915.
#
# The headers and the data come from the package, and the sources from the commit that it was built from. The options are
# the ones of its build (eng/icu.mk and eng/icu.wasi.mk there), which the configure script of ICU is not needed for.

project(icu-wasi-p3 CXX)

find_package(Git REQUIRED)

set(ICU_REPOSITORY https://github.com/dotnet/icu)
file(READ "${CLR_REPO_ROOT_DIR}/eng/Version.Details.xml" VERSION_DETAILS)
if (NOT VERSION_DETAILS MATCHES "Name=\"Microsoft.NETCore.Runtime.ICU.Transport\"[^/]*>[^/]*<Uri>[^<]*</Uri>[^<]*<Sha>([0-9a-f]+)</Sha>")
    message(FATAL_ERROR "eng/Version.Details.xml has no commit for Microsoft.NETCore.Runtime.ICU.Transport")
endif()
set(ICU_COMMIT ${CMAKE_MATCH_1})
set(ICU_CHECKOUT_DIR ${CMAKE_CURRENT_BINARY_DIR}/src)
set(ICU_STAMP_FILE ${CMAKE_CURRENT_BINARY_DIR}/src.commit)

set(ICU_PRESENT_COMMIT "")
if (EXISTS ${ICU_STAMP_FILE})
    file(READ ${ICU_STAMP_FILE} ICU_PRESENT_COMMIT)
endif()
if (NOT ICU_PRESENT_COMMIT STREQUAL ICU_COMMIT)
    # Only the directories that the libraries need: the whole repository is much larger.
    message(STATUS "Fetching the sources of ICU from ${ICU_REPOSITORY} at ${ICU_COMMIT}")
    file(REMOVE_RECURSE ${ICU_CHECKOUT_DIR})
    file(MAKE_DIRECTORY ${ICU_CHECKOUT_DIR})
    set(GIT_COMMAND ${GIT_EXECUTABLE} -C ${ICU_CHECKOUT_DIR})
    execute_process(COMMAND ${GIT_COMMAND} init -q COMMAND_ERROR_IS_FATAL ANY)
    execute_process(COMMAND ${GIT_COMMAND} config core.autocrlf false COMMAND_ERROR_IS_FATAL ANY)
    execute_process(COMMAND ${GIT_COMMAND} config core.sparseCheckout true COMMAND_ERROR_IS_FATAL ANY)
    execute_process(COMMAND ${GIT_COMMAND} remote add origin ${ICU_REPOSITORY} COMMAND_ERROR_IS_FATAL ANY)
    file(WRITE ${ICU_CHECKOUT_DIR}/.git/info/sparse-checkout "/icu/icu4c/source/common/\n/icu/icu4c/source/i18n/\n/icu/icu4c/source/stubdata/\n")
    foreach (ATTEMPT RANGE 1 3)
        execute_process(COMMAND ${GIT_COMMAND} fetch -q --depth 1 --filter=blob:none origin ${ICU_COMMIT} RESULT_VARIABLE ICU_RESULT)
        if (ICU_RESULT EQUAL 0)
            # Gets the files.
            execute_process(COMMAND ${GIT_COMMAND} checkout -q -f ${ICU_COMMIT} RESULT_VARIABLE ICU_RESULT)
        endif()
        if (ICU_RESULT EQUAL 0)
            break()
        endif()
    endforeach()
    if (NOT ICU_RESULT EQUAL 0)
        message(FATAL_ERROR "Fetching the sources of ICU from ${ICU_REPOSITORY} failed")
    endif()
    file(WRITE ${ICU_STAMP_FILE} ${ICU_COMMIT})
endif()

# None of the options of the other libraries: most of them are for warnings.
set_directory_properties(PROPERTIES COMPILE_OPTIONS "" COMPILE_DEFINITIONS "" INCLUDE_DIRECTORIES "")
add_compile_options(-Oz -fno-exceptions -w)
add_compile_definitions(
    U_STATIC_IMPLEMENTATION=1
    U_DISABLE_RENAMING=1
    UCONFIG_NO_FILTERED_BREAK_ITERATION=1
    UCONFIG_NO_REGULAR_EXPRESSIONS=1
    UCONFIG_NO_TRANSLITERATION=1
    UCONFIG_NO_FILE_IO=1
    U_CHARSET_IS_UTF8=1
    U_CHECK_DYLOAD=0
    U_ENABLE_DYLOAD=0
)

# The library with the sources of a directory of ICU, which has a list of them.
function(add_icu_library NAME DIRECTORY)
    set(ICU_SOURCE_DIR ${ICU_CHECKOUT_DIR}/icu/icu4c/source)
    file(STRINGS ${ICU_SOURCE_DIR}/${DIRECTORY}/sources.txt SOURCES)
    list(TRANSFORM SOURCES PREPEND ${ICU_SOURCE_DIR}/${DIRECTORY}/)
    add_library(${NAME} STATIC ${SOURCES})
    target_compile_definitions(${NAME} PRIVATE ${ARGN})
    target_include_directories(${NAME} PRIVATE ${ICU_SOURCE_DIR}/common ${ICU_SOURCE_DIR}/${DIRECTORY})
    install(TARGETS ${NAME} DESTINATION ${STATIC_LIB_DESTINATION} COMPONENT libs)
    install(TARGETS ${NAME} DESTINATION sharedFramework COMPONENT runtime)
endfunction()

add_icu_library(icuuc common U_COMMON_IMPLEMENTATION)
add_icu_library(icui18n i18n U_I18N_IMPLEMENTATION)
# No data: the application has a file of it, as a library of its own.
add_icu_library(icudata stubdata)
