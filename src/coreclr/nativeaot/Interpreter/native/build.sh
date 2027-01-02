#!/bin/bash
# Builds the C code for each target into native/obj. CLANG: one that can make WebAssembly, like that of Emscripten.
# WASM_FLAGS: empty for an app without SIMD ("WasmEnableSIMD=false").
cd "$(dirname "$0")" || exit 1
CLANG=${CLANG:-clang}
(cd .. && python gen-direct.py && python gen-ops.py) || exit 1

build() { # <folder> <object> <compiler> <flags...>
    local folder=$1 object=$2 compiler=$3; shift 3
    mkdir -p obj/$folder obj/$folder-all
    for all in "" "-DALL_LOOPS"; do
        "$compiler" "$@" $all -O3 -ffreestanding -fwrapv -fno-strict-aliasing -fno-math-errno -Wno-initializer-overrides \
            -Wno-extra-semi -Wno-parentheses-equality -c loop.c -o obj/$folder${all:+-all}/$object || exit 1
        for file in translate metadata types signatures members; do
            "$compiler" "$@" $all ${TRANSLATOR_OPT:--Os} -ffreestanding -fwrapv -fno-strict-aliasing -c $file.c -o obj/$folder${all:+-all}/$file.${object##*.} || exit 1
        done
    done
}
WASM="-mbulk-memory -mnontrapping-fptoint ${WASM_FLAGS--msimd128}"
# The WASI build has no WebAssembly exceptions: compiled code that throws returns, and C looks at a flag (EMULATED_EH).
build wasi interploop.o "$CLANG" --target=wasm32-wasip1 -DEMULATED_EH $WASM & wasi=$!
build browser interploop.o "$CLANG" --target=wasm32-unknown-emscripten $WASM & browser=$!
build threads interploop.o "$CLANG" --target=wasm32-unknown-emscripten -DGC_TRAP -pthread -matomics $WASM & threads=$!
build x64 interploop.obj "$CLANG" --target=x86_64-pc-windows-msvc -DGC_TRAP -funwind-tables & x64=$!
wait $wasi && wait $browser && wait $threads && wait $x64
