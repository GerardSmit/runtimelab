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
if defined WASM_HOST_EXECUTABLE (
  if /i not "!WASM_BINARY_TO_EXECUTE:~-5!" == ".wasm" (
    !WASM_HOST_EXECUTABLE! !WASM_BINARY_TO_EXECUTE! %3 %4 %5 %6 %7 %8 %9
    exit /b
  )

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
