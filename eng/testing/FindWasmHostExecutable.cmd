@echo off

:: Arguments:
::   1. The JS/WASM file name to execute.
:: Outputs:
::   WASM_HOST_EXECUTABLE   : the host command (may include additional host-specific arguments).
::   WASM_BINARY_TO_EXECUTE : full path of the file to execute.

set __WasmBinaryPathWithoutExtension=%~pdn1
set __WasmBinaryDirectory=%~pd1

if exist "%__WasmBinaryPathWithoutExtension%.js" (
  set __WasmBinaryExtension=.js
) else if exist "%__WasmBinaryDirectory%main.js" (
  set __WasmBinaryPathWithoutExtension=%__WasmBinaryDirectory%main
  set __WasmBinaryExtension=.js
) else if exist "%__WasmBinaryPathWithoutExtension%.mjs" (
  set __WasmBinaryExtension=.mjs
) else if exist "%__WasmBinaryDirectory%main.mjs" (
  set __WasmBinaryPathWithoutExtension=%__WasmBinaryDirectory%main
  set __WasmBinaryExtension=.mjs
) else if exist "%__WasmBinaryPathWithoutExtension%.wasm" (
  set __WasmBinaryExtension=.wasm
) else (
  exit /b
)

if "%__WasmBinaryExtension%" == ".wasm" (
  :: Assume wasmtime is in PATH.
  rem NAOT-LLVM: the same permissions as in FindWasmHostExecutable.sh.
  set WASM_HOST_EXECUTABLE=wasmtime run -S http -S inherit-network -S tcp -S udp -S allow-ip-name-lookup -S hostcall-fuel=4294967295 --dir=. --dir="%TEMP%"::/tmp
  REM TODO-LLVM: pins wasmtime to the last version with wasi-threads; remove once WASI threads are supported by the current host. See issue #411.
  rem NAOT-LLVM: a threaded build (WasmEnableThreads) is a WASI preview 1 module that needs wasi-threads.
  rem wasmtime 47 removed wasi-threads: see docs/using-nativeaot/wasi-threads.md.
  if "%WASM_ENABLE_THREADS%" == "true" (
    set __WasmtimeMajor=
    for /f "tokens=2 delims=. " %%v in ('wasmtime --version 2^>nul') do if not defined __WasmtimeMajor set __WasmtimeMajor=%%v
    if not defined __WasmtimeMajor goto :WasmtimeNoThreads
    if !__WasmtimeMajor! GTR 46 goto :WasmtimeNoThreads
    set WASM_HOST_EXECUTABLE=wasmtime run -W threads=y,shared-memory=y -S threads=y --dir=.
    rem NAOT-LLVM: WASI has no API for the processor count: pass the runtime's override on to the guest.
    if defined DOTNET_PROCESSOR_COUNT set WASM_HOST_EXECUTABLE=wasmtime run -W threads=y,shared-memory=y -S threads=y --env DOTNET_PROCESSOR_COUNT --dir=.
  )
  rem NAOT-LLVM: with WasiVersion=p3, it is a component with the cooperative threads of preview 3.
  if "%WASM_ENABLE_THREADS%" == "cooperative" set WASM_HOST_EXECUTABLE=!WASM_HOST_EXECUTABLE! -W component-model-threading=y -W max-wasm-stack=8388608 -W async-stack-size=16777216
) else (
  if "%NODEJS_EXECUTABLE%" == "" (
    :: When running tests locally, assume NodeJS is in PATH.
    set NODEJS_EXECUTABLE=node
  )

  set WASM_HOST_EXECUTABLE="!NODEJS_EXECUTABLE!" --stack-trace-limit=100
)

set WASM_BINARY_TO_EXECUTE=%__WasmBinaryPathWithoutExtension%%__WasmBinaryExtension%

if not defined WASM_HOST_EXECUTABLE (
  echo Failed to find the host to execute %WASM_BINARY_TO_EXECUTE%
  exit /b 1
)

:: NAOT-LLVM: a threaded build needs wasmtime 46 or older, see docs/using-nativeaot/wasi-threads.md.
exit /b 0

:WasmtimeNoThreads
echo Threaded WASI needs wasi-threads, which wasmtime 47 and later do not have, and 'wasmtime --version' says '%__WasmtimeMajor%' as its major version. Use wasmtime 46 or older ^(see docs/using-nativeaot/wasi-threads.md^). 1>&2
exit /b 1
