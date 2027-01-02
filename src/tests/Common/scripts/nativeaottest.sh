#!/usr/bin/env bash

# This script is a bridge that allows running NativeAOT compiled executables instead of using corerun.
#
# To use this script, set the CLRCustomTestLauncher environment variable to the full path of this script.
#
# The .cmd files of the individual tests will call this script to launch the test.
# This script gets the following arguments
# 1. Full path to the directory of the test binaries (the test .sh file is in there)
# 2. Filename of the test executable
# 3. - n. Additional arguments that were passed to the test .sh

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" &> /dev/null && pwd)
source $SCRIPT_DIR/../../../../eng/testing/FindWasmHostExecutable.sh "$1/native/$2"

# TODO-LLVM: NativeAOT tests on WebAssembly take a launch path of their own instead of the shared one; remove once the shared test launchers support NativeAOT on browser and WASI. See issue #421.
# NAOT-LLVM: with WASM_TEST_BROWSER set (to Chrome, for instance), a browser test which is a plain Emscripten program
# (<test>.js) runs in that browser instead of NodeJS. XHarness serves it with the cross-origin isolation headers which
# the shared memory of threads needs. The tests which come with a JS host of their own (main.js) still run in NodeJS.
if [ -n "${WASM_TEST_BROWSER:-}" ] && [[ "$WASM_BINARY_TO_EXECUTE" == *.js && "$WASM_BINARY_TO_EXECUTE" != */main.js ]]; then
  cp "$SCRIPT_DIR/nativeaottest-browser.html" "$1/native/"
  "$SCRIPT_DIR/../../../../dotnet.sh" xharness wasm test-browser --app="$1/native" --browser="$WASM_TEST_BROWSER" \
    --html-file=nativeaottest-browser.html --output-directory="$1/native/xharness-output" \
    --expected-exit-code="$CLRTestExpectedExitCode" --web-server-use-cop -- "$(basename "$WASM_BINARY_TO_EXECUTE")" "${@:3}"
  __XHarnessExitCode=$?
  [ $__XHarnessExitCode -eq 0 ] && exit "$CLRTestExpectedExitCode"
  exit $__XHarnessExitCode
fi

if [ -n "${WASM_HOST_EXECUTABLE}" ]; then
  # NAOT-LLVM: a test which hangs in its host fails by itself after this long, and its log says so. The shared test
  # watcher is not used with a custom launcher, so only the limit of the whole run would stop the test.
  __WasmTestLimit=""
  if command -v timeout > /dev/null; then
    __WasmTestLimit="timeout --verbose --kill-after=10 ${WASM_TEST_TIMEOUT:-600}"
  fi

  if [[ "$WASM_BINARY_TO_EXECUTE" != *.wasm ]]; then
    $__WasmTestLimit $WASM_HOST_EXECUTABLE "$WASM_BINARY_TO_EXECUTE" "${@:3}"
    exit $?
  fi

  # TODO-LLVM: exits with 0 instead of the upstream 100 because WASI hosts only report success or failure; remove once the launcher maps the exit code (wasi:cli exit-with-code). See issue #622.
  # "wasi:cli/exit" only signals success or failure, so we ask the test to print its exit code instead.
  __WasiStdErrFile="$WASM_BINARY_TO_EXECUTE.stderr"
  $__WasmTestLimit $WASM_HOST_EXECUTABLE --env DOTNET_WASI_PRINT_EXIT_CODE=1 "$WASM_BINARY_TO_EXECUTE" "${@:3}" 2> "$__WasiStdErrFile"
  __WasiExitCode=$?
  cat "$__WasiStdErrFile" 1>&2
  __WasiPrintedExitCode=$(awk '/^WASM EXIT -?[0-9]+/ { val = $3 } END { print val }' "$__WasiStdErrFile")
  rm -f "$__WasiStdErrFile"
  exit ${__WasiPrintedExitCode:-$__WasiExitCode}
else
  exename=$(basename $2 .dll)
  chmod +x $1/native/$exename
  $_DebuggerFullPath $1/native/$exename "${@:3}"
fi
