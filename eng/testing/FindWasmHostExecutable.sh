#!/usr/bin/env bash

exename=$(basename "$1" .wasm)
exename=$(basename "$exename" .dll)
exename=$(basename "$exename" .js)
dirname=$(dirname "$1")

node="node --stack_trace_limit=100"
WASM_HOST_ARGS_SEPERATOR=""

if [ -e "${dirname}/${exename}.js" ]; then
  WASM_HOST_EXECUTABLE=$node
  WASM_BINARY_TO_EXECUTE="${dirname}/${exename}.js"
elif [ -e "${dirname}/main.js" ]; then
  WASM_HOST_EXECUTABLE=$node
  WASM_BINARY_TO_EXECUTE="${dirname}/main.js"
elif [ -e "${dirname}/${exename}.mjs" ]; then
  WASM_HOST_EXECUTABLE=$node
  WASM_BINARY_TO_EXECUTE="${dirname}/${exename}.mjs"
elif [ -e "${dirname}/main.mjs" ]; then
  WASM_HOST_EXECUTABLE=$node
  WASM_BINARY_TO_EXECUTE="${dirname}/main.mjs"
elif [ -e "${dirname}/${exename}.wasm" ]; then
  # NAOT-LLVM: the same wasi:sockets and ip-name-lookup permissions that tests.wasi.targets gives xharness: the System.Net tests bind and connect to loopback.
  # The tests also need a directory for their temporary files.
  WASM_HOST_EXECUTABLE="wasmtime run -S http -S inherit-network -S tcp -S udp -S allow-ip-name-lookup -S hostcall-fuel=4294967295 --dir=. --dir=/tmp"
  # TODO-LLVM: pins wasmtime to the last version with wasi-threads; remove once WASI threads are supported by the current host. See issue #411.
  # NAOT-LLVM: a threaded build (WasmEnableThreads) is a WASI preview 1 module that needs wasi-threads.
  # wasmtime 47 removed wasi-threads: see docs/using-nativeaot/wasi-threads.md.
  if [ "${WASM_ENABLE_THREADS:-}" = "true" ]; then
    __wasmtimeVersion=$(wasmtime --version 2>/dev/null)
    __wasmtimeMajor=$(echo "$__wasmtimeVersion" | sed -n 's/^wasmtime \([0-9][0-9]*\)\..*/\1/p')
    if [ -z "$__wasmtimeMajor" ] || [ "$__wasmtimeMajor" -gt 46 ]; then
      echo "Threaded WASI needs wasi-threads, which wasmtime 47 and later do not have, and 'wasmtime --version' says '${__wasmtimeVersion:-nothing}'. Use wasmtime 46 or older (see docs/using-nativeaot/wasi-threads.md)." >&2
      exit 1
    fi
    WASM_HOST_EXECUTABLE="wasmtime run -W threads=y,shared-memory=y -S threads=y --dir=."
    # NAOT-LLVM: WASI has no API for the processor count: pass the runtime's override on to the guest.
    if [ -n "${DOTNET_PROCESSOR_COUNT:-}" ]; then
      WASM_HOST_EXECUTABLE="$WASM_HOST_EXECUTABLE --env DOTNET_PROCESSOR_COUNT"
    fi
  elif [ "${WASM_ENABLE_THREADS:-}" = "cooperative" ]; then
    # NAOT-LLVM: with WasiVersion=p3, it is a component with the cooperative threads of preview 3.
    WASM_HOST_EXECUTABLE="$WASM_HOST_EXECUTABLE -W component-model-threading=y -W max-wasm-stack=8388608 -W async-stack-size=16777216"
  fi
  WASM_BINARY_TO_EXECUTE="${dirname}/${exename}.wasm"
fi
