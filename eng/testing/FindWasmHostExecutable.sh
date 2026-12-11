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
  WASM_HOST_EXECUTABLE="wasmtime run -S http --dir=."
  # NAOT-LLVM: a threaded build (WasmEnableThreads) is a WASI preview 1 module that needs wasi-threads.
  if [ "${WASM_ENABLE_THREADS:-}" = "true" ]; then
    WASM_HOST_EXECUTABLE="wasmtime run -W threads=y,shared-memory=y -S threads=y --dir=."
  fi
  WASM_BINARY_TO_EXECUTE="${dirname}/${exename}.wasm"
fi
