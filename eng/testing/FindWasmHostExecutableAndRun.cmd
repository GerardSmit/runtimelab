@echo off
setlocal enabledelayedexpansion

call %~dp0FindWasmHostExecutable.cmd %1 || exit /b
if not defined WASM_BINARY_TO_EXECUTE (
  exit /b 1
)

set "__RestArgs="
for /f "tokens=1* delims= " %%a in ("%*") do set "__RestArgs=%%b"
echo !WASM_HOST_EXECUTABLE! "!WASM_BINARY_TO_EXECUTE!" !__RestArgs! && !WASM_HOST_EXECUTABLE! "!WASM_BINARY_TO_EXECUTE!" !__RestArgs!
