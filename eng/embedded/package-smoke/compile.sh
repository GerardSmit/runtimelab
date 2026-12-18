#!/usr/bin/env bash
set -euo pipefail
os=${1:?console}
app=${2:?managed DLL}
shift 2
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
sdk=${SDK:-$repo/artifacts/bin/coreclr/$os.arm.Release/aotsdk}
out=${OUT:-$repo/artifacts/package-smoke/$os}
mkdir -p "$out"
compiler=("${ILC:-ilc}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
if [[ $# -eq 0 ]]; then
    set -- "-r:$sdk/llvm/*.dll" "-r:$sdk/framework/*.dll"
fi
opts=()
modules=4
if [[ ${SMOKE_EXE:-OFF} == ON ]]; then
    case ${app##*/} in
        Reflection.dll) opts+=(--feature:System.Linq.Expressions.CanEmitObjectArrayDelegate=false) ;;
        DynamicGenerics.dll)
            opts+=("--rdxml:$repo/src/tests/nativeaot/SmokeTests/DynamicGenerics/rd.xml"
                   --feature:System.Linq.Expressions.CanEmitObjectArrayDelegate=false) ;;
        UnitTests.dll)
            opts+=(--runtimeknob:System.Globalization.PredefinedCulturesOnly=false
                   "--order:$repo/src/tests/nativeaot/SmokeTests/UnitTests/order.txt" "-r:${SMOKE_IL:-$repo/artifacts/package-smoke/tests/LlvmBlockAccess.IL.dll}") ;;
        Preinitialization.dll) opts+=(--reflectiondata:all) ;;
    esac
    opts+=(--stacktracedata:lines --feature:System.Diagnostics.StackTrace.IsSupported=true)
else
    opts+=(--nativelib --stacktracedata:none --resourcekeys:System.Private.CoreLib --feature:System.Diagnostics.StackTrace.IsSupported=false)
fi
if [[ $os == nds ]]; then
    modules=1
    opts+=(--runtimeknob:System.Threading.ThreadPool.MaxThreads=1 --runtimeknob:System.Threading.ThreadPool.MinThreads=1
           --feature:Internal.Runtime.MinimalFailFast=true --feature:Internal.Runtime.SmallThreadPoolStacks=true)
else
    opts+=(--initassembly:System.Private.StackTraceMetadata)
fi
case $os in
    nds) arch=arm; opts+=(--codegenopt:LlvmNdsThumb=1 --codegenopt:LlvmConsoleOz=1) ;;
    horizon|vita) arch=arm ;;
    wii|gamecube) arch=powerpc ;;
    wiiu) arch=powerpc; opts+=(--codegenopt:LlvmPpcDisableCrBits=1) ;;
    psp) arch=mipsel ;;
    *) exit 2 ;;
esac
"${compiler[@]}" "$app" "$@" "${opts[@]}" --targetos:linux --targetarch:"$arch" --codegen:llvm \
    --codegenopt:LlvmConsole="$os" --codegenopt:ObjectWriter=native --codegenopt:JitVerifyLlvmIR=1 \
    --feature:System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=false \
    --codegenopt:MaxLlvmModuleCount="$modules" --codegenopt:LlvmExceptionHandlingModel=emulated \
    --export-unmanaged-entrypoints --generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN \
    --directpinvoke:__Internal --directpinvoke:libSystem.Native --initassembly:System.Private.CoreLib --Os \
    --initassembly:System.Private.TypeLoader --initassembly:System.Private.Reflection.Execution --scanreflection --resilient \
    --feature:System.Globalization.Invariant=true --feature:System.Resources.UseSystemResourceKeys=true \
    --feature:System.Diagnostics.Tracing.EventSource.IsSupported=false \
    --feature:System.Diagnostics.Tracing.EventSource.EnableActivityTracking=false \
    --feature:System.Diagnostics.Debugger.IsSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled=false \
    --feature:System.Reflection.Metadata.MetadataUpdater.IsSupported=false --feature:System.StartupHookProvider.IsSupported=false \
    --feature:System.Runtime.InteropServices.BuiltInComInterop.IsSupported=false \
    --feature:System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization=false -o:"$out/app.o"
