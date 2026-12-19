#!/usr/bin/env bash
# Compile one fixed-signature leaf with ILC, then let LLVM prove it needs no runtime.
set -euo pipefail
target=${1:?nds or psp}
app=${2:?Coprocessor.dll}
shift 2
here=$(cd "$(dirname "$0")" && pwd -P)
out=${OUT:-"$PWD/artifacts/coprocessor/$target"}
mkdir -p "$out"
case "$target" in
    nds) arch=arm; flags=(-mtriple=armv4t-none-eabi -mcpu=arm7tdmi -float-abi=soft) ;;
    psp) arch=mipsel; flags=(-mtriple=mipsel-none-elf -mcpu=mips2 -mattr=+noabicalls,+soft-float) ;;
    *) exit 2 ;;
esac
compiler=("${ILC:-ilc}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
"${compiler[@]}" "$app" "$@" --targetos:linux --targetarch:"$arch" --codegen:llvm \
    --codegenopt:LlvmConsole="$target" --codegenopt:JitVerifyLlvmIR=1 --nativelib -O \
    --singlemethodtypename:"Coprocessor, Coprocessor" --singlemethodname:Mix \
    --codegenopt:ObjectWriter=bitcode -o:"$out/job.o"
mapfile -t methods < <(grep -v '\.data\.' "$out/job.results.txt")
[[ ${#methods[@]} == 1 ]]
llvm-dis "${methods[0]}" -o "$out/job.ll"
# The wrapper supplies a non-null buffer contract and a private empty shadow
# frame. Keep the optimized function only if all checks fold away naturally.
grep '^target ' "$out/job.ll" > "$out/entry.ll"
cat "$here/entry.ll" >> "$out/entry.ll"
llvm-link "$out/entry.ll" --internalize "${methods[0]}" -o "$out/linked.bc"
opt -passes='internalize,default<O3>,globaldce,verify' -internalize-public-api-list=mix \
    -S "$out/linked.bc" -o "$out/mix.ll"
if grep -Eq '^@|^declare| (call|invoke|br|switch|alloca|inttoptr) ' "$out/mix.ll"; then
    echo "Expected a straight-line coprocessor kernel without runtime dependencies" >&2
    exit 1
fi
llc "${flags[@]}" -filetype=obj "$out/mix.ll" -o "$out/mix.o"
llvm-nm -u "$out/mix.o" > "$out/undefined"
[[ ! -s $out/undefined ]]
llvm-size "$out/mix.o"
