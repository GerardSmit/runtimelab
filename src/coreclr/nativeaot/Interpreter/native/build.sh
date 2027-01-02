#!/bin/bash
# Builds the loop for each target into native/obj. CLANG: one that can make WebAssembly, like that of Emscripten.
cd "$(dirname "$0")" || exit 1
CLANG=${CLANG:-clang}
(cd .. && python gen-direct.py && python gen-ops.py) || exit 1

build() { # <folder> <object> <compiler> <flags...>
    local folder=$1 object=$2 compiler=$3; shift 3
    mkdir -p obj/$folder obj/$folder-all
    for all in "" "-DALL_LOOPS"; do
        "$compiler" "$@" $all -O3 -ffreestanding -fwrapv -fno-strict-aliasing -fno-math-errno -Wno-initializer-overrides \
            -Wno-extra-semi -Wno-parentheses-equality -c loop.c -o obj/$folder${all:+-all}/$object || exit 1
    done
}
WASM="-mbulk-memory -mnontrapping-fptoint"
# The WASI build has no WebAssembly exceptions, so there C does not call compiled code. TODO-LLVM: look at the flag for a
# thrown exception after such a call instead.
build wasi interploop.o "$CLANG" --target=wasm32-wasip1 $WASM & wasi=$!
build browser interploop.o "$CLANG" --target=wasm32-unknown-emscripten -DCALL_MANAGED $WASM & browser=$!
build threads interploop.o "$CLANG" --target=wasm32-unknown-emscripten -DCALL_MANAGED -DGC_TRAP -pthread -matomics $WASM & threads=$!
build x64 interploop.obj "$CLANG" --target=x86_64-pc-windows-msvc -DCALL_MANAGED -DGC_TRAP -funwind-tables & x64=$!
wait $wasi && wait $browser && wait $threads && wait $x64
