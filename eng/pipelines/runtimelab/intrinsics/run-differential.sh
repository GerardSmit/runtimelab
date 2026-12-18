#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Run on Linux x64 with AVX2, BMI1 and BMI2. LLVM_CONFIG and CXX select
# the LLVM installation and C++ compiler. DOTNET selects the SDK host.
# Set DOTNET_RUNTIME if the .NET 11 runtime lives under a different host.
set -euo pipefail

# Cross-run the ARM64 suite with an Arm64 .NET 11 runtime, for example
# ARM64_DOTNET=/path/to/arm64/dotnet ./run-differential.sh --arm64 \
#     qemu-aarch64 -L /usr/aarch64-linux-gnu -cpu max,sve-default-vector-length=16
lower_args=()
linker=${CXX:-clang++}
if [[ ${1:-} == --arm64 ]]; then
    lower_args+=(--arm64)
    linker=${ARM64_CC:-aarch64-linux-gnu-gcc}
    shift
fi
if [[ $(uname -s) != Linux || ($(uname -m) != x86_64 && ${#lower_args[@]} == 0) ]]; then
    echo "The differential test requires Linux and the x86 suite requires an x64 host." >&2
    exit 1
fi

script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo_dir=$(cd -- "$script_dir/../../../.." && pwd)
llvm_config=${LLVM_CONFIG:-llvm-config}
llvm_version=$("$llvm_config" --version)
if (( ${llvm_version%%.*} < 22 )); then
    echo "LLVM 22 or newer is required. Found $llvm_version." >&2
    exit 1
fi

sdk_host=(bash "$repo_dir/eng/common/dotnet.sh")
if [[ -n ${DOTNET:-} ]]; then
    sdk_host=("$DOTNET")
fi
runtime_host=("${sdk_host[@]}")
if [[ -n ${DOTNET_RUNTIME:-} ]]; then
    runtime_host=("$DOTNET_RUNTIME")
fi

build_dir=$(mktemp -d)
trap 'rm -rf -- "$build_dir"' EXIT

sdk_dir=
while IFS= read -r line; do
    if [[ $line =~ ^([0-9][^[:space:]]*)\ \[(.*)\]$ ]]; then
        sdk_dir="${BASH_REMATCH[2]}/${BASH_REMATCH[1]}"
    fi
done < <("${sdk_host[@]}" --list-sdks)
if [[ -z $sdk_dir ]]; then
    echo "A .NET SDK with Roslyn is required. Choose its host with DOTNET." >&2
    exit 1
fi

runtime_dir=
while IFS= read -r line; do
    if [[ $line =~ ^Microsoft.NETCore.App\ (11\.[^[:space:]]*)\ \[(.*)\]$ ]]; then
        runtime_version=${BASH_REMATCH[1]}
        runtime_dir="${BASH_REMATCH[2]}/$runtime_version"
    fi
done < <("${runtime_host[@]}" --list-runtimes)
if [[ -z $runtime_dir ]]; then
    echo "A .NET 11 runtime is required. Choose its host with DOTNET_RUNTIME." >&2
    exit 1
fi

references=()
if (( ${#lower_args[@]} )); then
    references+=(-main:ArmTest -nowarn:SYSLIB5003 "$script_dir/ArmDifferential.cs"
        "$repo_dir/src/coreclr/tools/aot/ILCompiler.LLVM/Compiler/LlvmIntrinsicILProvider."{Sve,AdvSimd}.cs)
fi
for assembly in "$runtime_dir"/*.dll; do
    references+=("-r:$assembly")
done
"${sdk_host[@]}" "$sdk_dir/Roslyn/bincore/csc.dll" -nologo -noconfig -nostdlib -unsafe -optimize -nullable:enable \
    "${references[@]}" "-out:$build_dir/Differential.dll" "$script_dir/Differential.cs"
printf '{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"%s"}}}\n' \
    "$runtime_version" > "$build_dir/Differential.runtimeconfig.json"

"${runtime_host[@]}" "$build_dir/Differential.dll" > "$build_dir/signatures.txt"

read -r -a llvm_cxxflags <<< "$("$llvm_config" --cxxflags)"
read -r -a llvm_libraries <<< "$("$llvm_config" --libs core asmparser)"
read -r -a llvm_system_libraries <<< "$("$llvm_config" --system-libs)"
llvm_libdir=$("$llvm_config" --libdir)
"${CXX:-clang++}" "${llvm_cxxflags[@]}" -I "$repo_dir/src/coreclr/jit" "$script_dir/LowerIntrinsics.cpp" \
    -L "$llvm_libdir" "-Wl,-rpath,$llvm_libdir" "${llvm_libraries[@]}" "${llvm_system_libraries[@]}" \
    -o "$build_dir/lower"
"$build_dir/lower" "${lower_args[@]}" < "$build_dir/signatures.txt" > "$build_dir/intrinsics.ll"
# Exercise the IR optimizer as well as instruction selection. llc -O2 alone
# does not run the inliner, SROA or the rest of the middle-end pipeline.
llvm_bin=$("$llvm_config" --bindir)
"$llvm_bin/opt" -passes='default<O2>,verify' "$build_dir/intrinsics.ll" -o "$build_dir/optimized.bc"
"$llvm_bin/llc" -O2 -relocation-model=pic -filetype=obj \
    "$build_dir/optimized.bc" -o "$build_dir/intrinsics.o"
"$linker" -shared "$build_dir/intrinsics.o" -o "$build_dir/intrinsics.so"

if (( ${#lower_args[@]} )); then
    runtime_host=("${ARM64_DOTNET:?Set ARM64_DOTNET to the Arm64 .NET 11 host}")
fi

# Pass an emulator and its arguments before the reference host, for example
# REQUIRE_ALL_INTRINSICS=1 DOTNET_EnableAVX10v2=1 DOTNET_EnableDiagnostics=0 ./run-differential.sh sde64 -dmr --
DOTNET_TieredCompilation=0 "$@" "${runtime_host[@]}" "$build_dir/Differential.dll" "$build_dir/intrinsics.so"
