#!/usr/bin/env bash
# Compile the managed SIMD smoke method without linking or booting a console.
set -euo pipefail

os=${1:?expected a console name}
smoke=${2:?expected the managed Smoke.dll}
shift 2
case "$os" in
    wii|gamecube|wiiu) arch=powerpc; format=elf32-powerpc ;;
    psp) arch=mipsel; format=elf32-mips ;;
    horizon|vita) arch=arm; format=elf32-littlearm ;;
    *) echo "Unknown console: $os" >&2; exit 1 ;;
esac

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
compiler=("${ILC:-ilc}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
flags=("$smoke" "$@" --targetos:linux --targetarch:"$arch" --codegen:llvm
    --codegenopt:LlvmConsole="$os" --codegenopt:JitVerifyLlvmIR=1
    --singlemethodtypename:"EmbeddedSmoke.Simd, $(basename "$smoke" .dll)"
    --singlemethodname:Check --nativelib -O)

for mode in native bitcode; do
    "${compiler[@]}" "${flags[@]}" --codegenopt:ObjectWriter="$mode" -o:"$work/$mode.o"
    methods=0
    data=0
    while IFS= read -r file; do
        [[ -s "$file" ]]
        if [[ "$mode" == native ]]; then
            llvm-readobj --file-header "$file" > "$work/header"
            grep -F "Format: $format" "$work/header"
        else
            llvm-dis "$file" -o "$work/module.ll"
            grep -F 'target triple =' "$work/module.ll"
        fi
        if [[ "$file" == *.data.* ]]; then
            data=1
            continue
        fi
        methods=1
        if [[ "$mode" == native ]]; then
            case "$os" in
                horizon)
                    llvm-objdump -d --mcpu=mpcore "$file" > "$work/asm"
                    for op in uadd8 usub8 uadd16 usub16; do grep -qw "$op" "$work/asm"; done ;;
                vita)
                    llvm-objdump -d --triple=thumbv7-none-eabihf --mcpu=cortex-a9 "$file" > "$work/asm"
                    for op in vadd vsub vmul; do grep -Fq "$op.f32" "$work/asm"; done ;;
                *)
                    llvm-nm -u "$file" > "$work/symbols"
                    for op in Add Subtract Multiply; do grep -qw "RhpSimd${op}Single" "$work/symbols"; done ;;
            esac
        fi
    done < "$work/$mode.results.txt"
    (( methods && data ))
done
