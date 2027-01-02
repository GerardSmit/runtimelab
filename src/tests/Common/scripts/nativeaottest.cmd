@rem This script is a bridge that allows running NativeAOT compiled executables instead of using corerun.
@rem
@rem To use this script, set the CLRCustomTestLauncher environment variable to the full path of this script.
@rem
@rem The .cmd files of the individual tests will call this script to launch the test.
@rem This script gets the following arguments
@rem 1. Full path to the directory of the test binaries (the test .cmd file is in there)
@rem 2. Filename of the test executable
@rem 3. - n. Additional arguments that were passed to the test .cmd

call %~dp0..\..\..\..\eng\testing\FindWasmHostExecutable.cmd %1\native\%2 || exit /b
REM TODO-LLVM: NativeAOT tests on WebAssembly take a launch path of their own instead of the shared one; remove once the shared test launchers support NativeAOT on browser and WASI. See issue #421.
@rem NAOT-LLVM: with WASM_TEST_BROWSER set (to Chrome, for instance), a browser test which is a plain Emscripten program
@rem (<test>.js) runs in that browser instead of NodeJS. XHarness serves it with the cross-origin isolation headers which
@rem the shared memory of threads needs. The tests which come with a JS host of their own (main.js) still run in NodeJS.
for %%i in ("!WASM_BINARY_TO_EXECUTE!") do set __WasmProgram=%%~nxi
if defined WASM_TEST_BROWSER if /i "!__WasmProgram:~-3!" == ".js" if /i not "!__WasmProgram!" == "main.js" (
  copy /y "%~dp0nativeaottest-browser.html" "%1\native\" > nul
  call "%~dp0..\..\..\..\dotnet.cmd" xharness wasm test-browser --app="%1\native" --browser=%WASM_TEST_BROWSER% --html-file=nativeaottest-browser.html --output-directory="%1\native\xharness-output" --expected-exit-code=%CLRTestExpectedExitCode% --web-server-use-cop -- !__WasmProgram! %3 %4 %5 %6 %7 %8 %9
  if !ERRORLEVEL! == 0 exit /b %CLRTestExpectedExitCode%
  exit /b !ERRORLEVEL!
)
if defined WASM_HOST_EXECUTABLE (
  if /i not "!WASM_BINARY_TO_EXECUTE:~-5!" == ".wasm" (
    !WASM_HOST_EXECUTABLE! !WASM_BINARY_TO_EXECUTE! %3 %4 %5 %6 %7 %8 %9
    exit /b
  )

  REM TODO-LLVM: exits with 0 instead of the upstream 100 because WASI hosts only report success or failure; remove once the launcher maps the exit code, for example wasi:cli exit-with-code. See issue #622.
  @rem "wasi:cli/exit" only signals success or failure, so we ask the test to print its exit code instead.
  set __WasiStdErrFile=!WASM_BINARY_TO_EXECUTE!.stderr
  !WASM_HOST_EXECUTABLE! --env DOTNET_WASI_PRINT_EXIT_CODE=1 !WASM_BINARY_TO_EXECUTE! %3 %4 %5 %6 %7 %8 %9 2> "!__WasiStdErrFile!"
  set __WasiExitCode=!ERRORLEVEL!
  type "!__WasiStdErrFile!" 1>&2
  for /f "tokens=3" %%i in ('findstr /b /c:"WASM EXIT " "!__WasiStdErrFile!"') do set __WasiExitCode=%%i
  del /q "!__WasiStdErrFile!"
  exit /b !__WasiExitCode!
)

@rem File name of the test executable is the original assembly, so swap .dll for .exe
set __ExeFileName=%2
set __ExeFileName=%__ExeFileName:~0,-4%.exe

%_DebuggerFullPath% %1\native\%__ExeFileName% %3 %4 %5 %6 %7 %8 %9
