#!/usr/bin/env bash
# Build the ARM9 managed smoke ROM with the compiler and libraries of one layout.
set -euo pipefail

repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
sdk="${SDK:-$repo/artifacts/bin/coreclr/nds.arm.Release/aotsdk}"
out="${OUT:-$repo/artifacts/nds/probe}"
sdk="$(cd "$sdk" && pwd -P)"
mkdir -p "$out"
out="$(cd "$out" && pwd -P)"
export PATH="${DEVKITARM:-$DEVKITPRO/devkitARM}/bin:$DEVKITPRO/tools/bin:$PATH"
compiler=("${ILC:-ilc}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
probe="${1:?expected Probe.dll, optionally followed by ILC references}"
shift
if [[ $# -eq 0 ]]; then
    set -- "-r:$sdk/llvm/System.Private.CoreLib.dll" "-r:$sdk/framework/System.Runtime.dll" \
        "-r:$sdk/framework/System.Runtime.InteropServices.dll" "-r:$sdk/framework/System.Threading.dll"
fi

options=()
defines=()
if [[ ${NAOT_NDS_OZ:-OFF} == ON ]]; then options+=(--codegenopt:LlvmConsoleOz=1); fi
if [[ ${NAOT_NDS_THUMB:-OFF} == ON ]]; then options+=(--codegenopt:LlvmNdsThumb=1); fi
if [[ ${NAOT_NDS_TRIM:-OFF} == ON ]]; then options+=(--feature:Internal.Runtime.MinimalFailFast=true); fi
if [[ ${NAOT_NDS_GRAPH:-OFF} == ON ]]; then
    options+=(--dgmllog:"$out/probe.dgml" --fulllog --scandgmllog:"$out/scan.dgml" --scanfulllog)
fi
if [[ ${NAOT_NDS_INTEGER_IO:-OFF} == ON ]]; then defines+=(-DNAOT_NDS_INTEGER_IO); fi

"${compiler[@]}" "$probe" "$@" "${options[@]}" --targetos:linux --targetarch:arm --codegen:llvm \
    --codegenopt:LlvmConsole=nds --codegenopt:ObjectWriter=native --codegenopt:JitVerifyLlvmIR=1 \
    --codegenopt:MaxLlvmModuleCount=4 --codegenopt:LlvmExceptionHandlingModel=emulated \
    --nativelib --export-unmanaged-entrypoints --generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN \
    --directpinvoke:libSystem.Native --initassembly:System.Private.CoreLib --Os \
    --reflectiondata:none --stacktracedata:none --resourcekeys:System.Private.CoreLib \
    --feature:System.Globalization.Invariant=true --feature:System.Resources.UseSystemResourceKeys=true \
    --feature:System.Diagnostics.Tracing.EventSource.IsSupported=false \
    --feature:System.Diagnostics.Tracing.EventSource.EnableActivityTracking=false \
    --feature:System.Diagnostics.StackTrace.IsSupported=false --feature:System.Diagnostics.Debugger.IsSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled=false \
    --feature:System.Reflection.Metadata.MetadataUpdater.IsSupported=false --feature:System.StartupHookProvider.IsSupported=false \
    --feature:System.Runtime.InteropServices.BuiltInComInterop.IsSupported=false \
    --feature:System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization=false -o:"$out/probe.o"

# A second compile can produce fewer partitions than the first.
mapfile -t objects < "$out/probe.results.txt"
link_rom() {
    local name=$1
    shift
    arm-none-eabi-g++ "$@" "${defines[@]}" -mcpu=arm946e-s -mfloat-abi=soft -marm -specs="$DEVKITPRO/calico/share/ds9.specs" \
        -Wl,--no-enum-size-warning,-Map,"$out/$name.map" -D__NDS__ -DARM9 \
        -I"$DEVKITPRO/libnds/include" -I"$DEVKITPRO/calico/include" \
        -L"$DEVKITPRO/libnds/lib" -L"$DEVKITPRO/calico/lib" -L"$sdk" \
        "$repo/src/tests/nativeaot/Embedded/Nds/main.cpp" "${objects[@]}" "$sdk/libbootstrapperdll.Llvm.o" \
        -Wl,--start-group -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm \
        -lSystem.Native -laotminipal -lnds9 -lcalico_ds9 -lm -Wl,--end-group -o "$out/$name.elf"
    arm-none-eabi-size "$out/$name.elf"
    ndstool -c "$out/$name.nds" -9 "$out/$name.elf" -7 "$DEVKITPRO/calico/bin/ds7_maine.elf"
}

link_rom probe
if [[ ${NAOT_NDS_BENCHMARK:-OFF} == ON ]]; then
    link_rom benchmark -DNAOT_NDS_BENCHMARK
fi
