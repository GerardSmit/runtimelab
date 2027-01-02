@if not defined _echo @echo off
rem
rem This file invokes cmake and generates the build system for windows.

set __argCount=0
for %%x in (%*) do set /A __argCount+=1

if %__argCount% lss 4 goto :USAGE
if %1=="/?" goto :USAGE

set __Os=%5
set "__repoRoot=%~dp0..\.."
:: normalize
for %%i in ("%__repoRoot%") do set "__repoRoot=%%~fi"

:: Set up the EMSDK environment before setlocal so that it propagates to the caller.
REM TODO-LLVM: Emscripten is located through EMSDK and its emsdk_env script; remove once the repo's provisioned Emscripten SDK is used. See issue #408.
:: NAOT-LLVM: unlike upstream, which locates its Emscripten SDK via EMSDK_PATH, the EMSDK environment variable
:: points to it: either a regular emsdk installation or the SDK that the provision.emsdk subset composes.
if /i not "%__Os%" == "browser" goto :AfterEmsdkEnv
if "%EMSDK%" == "" (
    echo Error: Should set EMSDK environment variable pointing to emsdk root.
    exit /B 1
)
set "EMSDK_QUIET=1"
REM TODO-LLVM: clears MSYSTEM for a regular emsdk's env script; remove once the provisioned Emscripten SDK is used. See issue #408.
:: NAOT-LLVM: under Git Bash, MSYSTEM makes emsdk_env.bat print bash commands and MSYS paths instead of setting the variables.
set "MSYSTEM="
:: A regular emsdk installation has "emsdk_env.bat", the composed SDK has "emsdk_env.cmd".
if exist "%EMSDK%\emsdk_env.bat" (
    call "%EMSDK%\emsdk_env.bat"
) else (
    call "%EMSDK%\emsdk_env.cmd"
)

:AfterEmsdkEnv

setlocal enabledelayedexpansion

set __SourceDir=%1
set __IntermediatesDir=%2
set __VSVersion=%3
set __Arch=%4
set __CmakeGenerator=Visual Studio
set __UseEmcmake=0

if /i "%__Ninja%" == "1" (
    set __CmakeGenerator=Ninja
) else (
    if /i NOT "%__Arch%" == "wasm" (
        if /i "%__VSVersion%" == "18.0" (set __CmakeGenerator=%__CmakeGenerator% 18 2026)
        if /i "%__VSVersion%" == "17.0" (set __CmakeGenerator=%__CmakeGenerator% 17 2022)

        if /i "%__Arch%" == "x64" (set __ExtraCmakeParams=%__ExtraCmakeParams% -A x64)
        if /i "%__Arch%" == "arm" (set __ExtraCmakeParams=%__ExtraCmakeParams% -A ARM)
        if /i "%__Arch%" == "arm64" (set __ExtraCmakeParams=%__ExtraCmakeParams% -A ARM64)
        if /i "%__Arch%" == "x86" (set __ExtraCmakeParams=%__ExtraCmakeParams% -A Win32)
    ) else (
        set __CmakeGenerator=NMake Makefiles
    )
)

if /i "%__Arch%" == "wasm" (
    if "%__Os%" == "" (
        echo Error: Please add target OS parameter
        exit /B 1
    )
    if /i "%__Os%" == "browser" (
        if "%EMSDK%" == "" (
            echo Error: Should set EMSDK environment variable pointing to emsdk root.
            exit /B 1
        )

        rem NAOT-LLVM: a regular emsdk installation has Emscripten under "upstream", the composed SDK at its root.
        set "__EmscriptenRoot=%EMSDK%/emscripten"
        if exist "%EMSDK%\upstream\emscripten" set "__EmscriptenRoot=%EMSDK%/upstream/emscripten"
        set __ExtraCmakeParams=!__ExtraCmakeParams! "-DCMAKE_TOOLCHAIN_FILE=!__EmscriptenRoot!/cmake/Modules/Platform/Emscripten.cmake"
        set CMakeToolPrefix=emcmake
        rem Use WASM-specific tryrun cache to speed up CMake configure
        set __ExtraCmakeParams="-C %__repoRoot%/eng/native/tryrun.browser.cmake" !__ExtraCmakeParams!
    )
    if /i "%__Os%" == "wasi" (
        if "%WASI_SDK_PATH%" == "" (
            call "%__repoRoot%\eng\wasm\wasm-tool-cache.cmd" wasi-sdk "%__repoRoot%\eng\wasm\wasi-sdk-version.txt" "%__repoRoot%"
            if "!WASM_TOOL_CACHE_RESULT!" == "" (
                echo Error: Should set WASI_SDK_PATH environment variable pointing to WASI SDK root.
                exit /B 1
            )
            set "WASI_SDK_PATH=!WASM_TOOL_CACHE_RESULT!"
        )
        set __CmakeGenerator=Ninja
        set __ExtraCmakeParams=%__ExtraCmakeParams% -DCLR_CMAKE_TARGET_OS=wasi "-DCMAKE_TOOLCHAIN_FILE=!WASI_SDK_PATH!/share/cmake/wasi-sdk-p2.cmake"
    )
) else (
    set __ExtraCmakeParams=%__ExtraCmakeParams%  "-DCMAKE_SYSTEM_VERSION=10.0"
)

if /i "%__Os%" == "android" (
    :: Keep in sync with $(AndroidApiLevelMin) in Directory.Build.props in the repository rooot
    set __ANDROID_API_LEVEL=24
    if "%ANDROID_NDK_ROOT%" == "" (
        echo Error: You need to set the ANDROID_NDK_ROOT environment variable pointing to the Android NDK root.
        exit /B 1
    )

    set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_BUILD=1" "-DANDROID_CPP_FEATURES='no-rtti exceptions'"
    set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_PLATFORM=android-!__ANDROID_API_LEVEL!" "-DANDROID_NATIVE_API_LEVEL=!__ANDROID_API_LEVEL!"

    if "%__Arch%" == "x64" (
        set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_ABI=x86_64"
    )
    if "%__Arch%" == "x86" (
        set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_ABI=x86"
    )
    if "%__Arch%" == "arm64" (
        set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_ABI=arm64-v8a"
    )
    if "%__Arch%" == "arm" (
        set __ExtraCmakeParams=!__ExtraCmakeParams! "-DANDROID_ABI=armeabi-v7a"
    )

    set __ExtraCmakeParams=!__ExtraCmakeParams! "-DCMAKE_TOOLCHAIN_FILE='%ANDROID_NDK_ROOT:\=/%/build/cmake/android.toolchain.cmake'" "-C %__repoRoot%/eng/native/tryrun.cmake"
)

:loop
if [%6] == [] goto end_loop
set __ExtraCmakeParams=%__ExtraCmakeParams% %6
shift
goto loop
:end_loop

REM TODO-LLVM: swaps in our threads toolchain; remove once the WASI SDK's threads toolchain works. See issue #411.
:: NAOT-LLVM: a threaded WASI build (WasmEnableThreads) needs the shared memory toolchain (wasm32-wasip1-threads).
if /i "%__Os%" == "wasi" (
    set "__WasiThreads=0"
    if not "!__ExtraCmakeParams:USE_PTHREADS=!" == "!__ExtraCmakeParams!" set "__WasiThreads=1"
    if not "!__ExtraCmakeParams:WASM_ENABLE_THREADS=!" == "!__ExtraCmakeParams!" set "__WasiThreads=1"
    if "!__WasiThreads!" == "1" set "__ExtraCmakeParams=!__ExtraCmakeParams:%WASI_SDK_PATH%/share/cmake/wasi-sdk-p2.cmake=%__repoRoot%/eng/native/wasi-sdk-p1-threads.cmake!"
    REM With WasiVersion=p3, the threads are the cooperative threads of the component model.
    if not "!__ExtraCmakeParams:WASI_COOPERATIVE_THREADS=!" == "!__ExtraCmakeParams!" set "__ExtraCmakeParams=!__ExtraCmakeParams:wasi-sdk-p1-threads.cmake=wasi-sdk-p3-threads.cmake!"
)

set __ExtraCmakeParams="-DCMAKE_INSTALL_PREFIX=%__CMakeBinDir%" "-DCLR_CMAKE_HOST_ARCH=%__Arch%" %__ExtraCmakeParams%

set __CmdLineOptionsUpToDateFile=%__IntermediatesDir%\cmake_cmd_line.txt
set __CMakeCmdLineCache=
if not "%__ConfigureOnly%" == "1" (
    REM MSBuild can't reload from a CMake reconfigure during build correctly, so only do this
    REM command-line up to date check for non-VS generators.
    if "%__CmakeGenerator:Visual Studio=%" == "%__CmakeGenerator%" (
        if exist "%__CmdLineOptionsUpToDateFile%" (
            set /p __CMakeCmdLineCache=<"%__CmdLineOptionsUpToDateFile%"
            REM Strip the extra space from the end of the cached command line
            if "!__ExtraCmakeParams!" == "!__CMakeCmdLineCache:~0,-1!" (
                echo The CMake command line is the same as the last run. Skipping running CMake.
                exit /B 0
            ) else (
                echo The CMake command line differs from the last run. Running CMake again.
            )
        )
    )
)

if /i "%CMakeToolPrefix%" == "emcmake" (
    REM NAOT-LLVM: keep the errors of emsdk_env visible.
    call "!EMSDK!/emsdk_env" > nul
)
echo %CMakeToolPrefix% "%CMakePath% %__ExtraCmakeParams% --no-warn-unused-cli -G %__CmakeGenerator% -B %__IntermediatesDir% -S %__SourceDir%"
%CMakeToolPrefix% "%CMakePath%" %__ExtraCmakeParams% --no-warn-unused-cli -G "%__CmakeGenerator%" -B %__IntermediatesDir% -S %__SourceDir%

if "%errorlevel%" == "0" (
    echo %__ExtraCmakeParams% > %__CmdLineOptionsUpToDateFile%

    REM Avoid importing repo-level build props and targets into generated vcxprojs, it can confuse VS
    if "!__CmakeGenerator:~0,13!" == "Visual Studio" (
        echo ^<Project^>^</Project^> > !__IntermediatesDir!\Directory.Build.props
        echo ^<Project^>^</Project^> > !__IntermediatesDir!\Directory.Build.targets
    )
)

endlocal
exit /B %errorlevel%

:USAGE
  echo "Usage..."
  echo "gen-buildsys.cmd <path to top level CMakeLists.txt> <path to location for intermediate files> <VSVersion> <arch> <os>"
  echo "Specify the path to the top level CMake file"
  echo "Specify the VSVersion to be used, e. g. 17.0 for VS2022"
  EXIT /B 1
