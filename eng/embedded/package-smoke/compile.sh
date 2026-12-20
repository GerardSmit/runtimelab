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
# A closed-world image without the type loader. See eng/embedded/overlays/README.md.
static_types=${EMBEDDED_STATIC_TYPES:-OFF}
if [[ $static_types == ON && $# -eq 0 ]]; then
    set -- "-r:$sdk/llvm/System.Private.CoreLib.dll" "-r:$sdk/framework/*.dll"
elif [[ $# -eq 0 ]]; then
    set -- "-r:$sdk/llvm/*.dll" "-r:$sdk/framework/*.dll"
fi
opts=()
modules=4
profile=${NativeAotEmbeddedProfile:-}
if [[ -z $profile && -f ${app%.dll}.profile ]]; then
    profile=$(tr -d '\r\n' < "${app%.dll}.profile")
fi
profile=${profile:-Full}
optimization=O2
case "$profile" in
    Full) ;;
    Compact|Minimal)
        if [[ $os != horizon || ${SMOKE_EXE:-OFF} == ON ]]; then
            echo "Compact and Minimal require a 3DS library smoke test" >&2
            exit 1
        fi
        optimization=Oz
        opts+=(--feature:Internal.Runtime.MinimalFailFast=true
               --feature:Internal.Runtime.SmallThreadPoolStacks=true --runtimeknob:System.Threading.ThreadPool.MinThreads=1)
        if [[ $profile == Minimal ]]; then
            opts+=(--codegenopt:LlvmHorizonThumb=1 --codegenopt:LlvmConsoleMergeFunctions=1)
        fi ;;
    *) echo "Unknown NativeAotEmbeddedProfile: $profile" >&2; exit 1 ;;
esac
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
    # Older SDKs have no thread policy file.
    minimum=1 maximum=1
    if [[ -f $sdk/embedded-threads.txt ]]; then
        read -r minimum maximum < "$sdk/embedded-threads.txt"
        [[ $minimum =~ ^[1-9][0-9]{0,4}$ && $maximum =~ ^[1-9][0-9]{0,4}$ ]] &&
            (( minimum <= maximum && maximum <= 32767 )) || { echo "Invalid thread pool limits" >&2; exit 1; }
    fi
    opts+=("--runtimeknob:System.Threading.ThreadPool.MaxThreads=$maximum" "--runtimeknob:System.Threading.ThreadPool.MinThreads=$minimum"
           --feature:Internal.Runtime.MinimalFailFast=true --feature:Internal.Runtime.SmallThreadPoolStacks=true)
elif [[ $profile == Full ]]; then
    opts+=(--initassembly:System.Private.StackTraceMetadata)
fi
if [[ -n ${LLVM_OPTIMIZATION:-} && $os != horizon ]]; then
    echo "LLVM_OPTIMIZATION requires horizon" >&2
    exit 1
fi
case ${LLVM_OPTIMIZATION:-$optimization} in
    O2) ;;
    Oz) opts+=(--codegenopt:LlvmConsoleOz=1) ;;
    *) echo "Expected LLVM_OPTIMIZATION=O2 or Oz" >&2; exit 1 ;;
esac
if [[ -n ${LLVM_MODULES:-} ]]; then
    [[ $LLVM_MODULES =~ ^[1-9][0-9]*$ ]] || { echo "Invalid LLVM_MODULES" >&2; exit 1; }
    modules=$LLVM_MODULES
fi
if [[ ${DEPENDENCY_GRAPH:-OFF} == ON ]]; then
    opts+=("--dgmllog:$out/compile.dgml" "--scandgmllog:$out/scan.dgml")
fi
case $os in
    nds)
        arch=arm
        if [[ ${EMBEDDED_INLINE_TYPE_CACHE:-OFF} == ON ]]; then
            [[ $static_types == ON ]] || { echo "EMBEDDED_INLINE_TYPE_CACHE requires EMBEDDED_STATIC_TYPES=ON" >&2; exit 1; }
            opts+=(--feature:Internal.Runtime.EmbeddedInlineTypeCache=true)
        fi
        opts+=(--codegenopt:LlvmNdsThumb=1 --codegenopt:LlvmConsoleOz=1)
        ;;
    horizon|vita) arch=arm ;;
    wii|gamecube) arch=powerpc ;;
    wiiu) arch=powerpc; opts+=(--codegenopt:LlvmPpcDisableCrBits=1) ;;
    psp) arch=mipsel ;;
    *) exit 2 ;;
esac
# Code for the code overlay cache (eng/embedded/overlays): bodies that the packer can move
# between cache slots, and string literals that stay in storage until their first use.
if [[ ${OVERLAY_LITERALS:-OFF} == ON ]]; then
    opts+=(--codegenopt:LlvmMovableCode=1 --codegenopt:LlvmLazyLiterals=1)
elif [[ ${OVERLAY_CODE:-OFF} == ON ]]; then
    opts+=(--codegenopt:LlvmMovableCode=1)
fi
# The console's Stream.CopyTo buffer (NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE in its toolchain file),
# carried by the SDK, or EMBEDDED_STREAM_COPY_BUFFER_SIZE for this build.
if [[ -n ${EMBEDDED_STREAM_COPY_BUFFER_SIZE:-} ]]; then
    [[ $EMBEDDED_STREAM_COPY_BUFFER_SIZE =~ ^[0-9]{1,5}$ ]] && (( EMBEDDED_STREAM_COPY_BUFFER_SIZE <= 81920 )) ||
        { echo "EMBEDDED_STREAM_COPY_BUFFER_SIZE must be 0..81920 bytes" >&2; exit 1; }
    if (( EMBEDDED_STREAM_COPY_BUFFER_SIZE > 0 )); then
        sed "s/@NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE@/$EMBEDDED_STREAM_COPY_BUFFER_SIZE/" \
            "$repo/eng/embedded/stream-buffers.xml.in" > "$out/stream-buffers.xml"
        opts+=("--substitution:$out/stream-buffers.xml")
    fi
elif [[ -f $sdk/stream-buffers.xml ]]; then
    opts+=("--substitution:$sdk/stream-buffers.xml")
fi
reflection=(--initassembly:System.Private.TypeLoader --initassembly:System.Private.Reflection.Execution --scanreflection)
if [[ $static_types == ON ]]; then
    reflection=(--reflectiondata:none --feature:Internal.Runtime.EmbeddedStaticTypes=true)
fi
"${compiler[@]}" "$app" "$@" "${opts[@]}" --targetos:linux --targetarch:"$arch" --codegen:llvm \
    --codegenopt:LlvmConsole="$os" --codegenopt:ObjectWriter=native --codegenopt:JitVerifyLlvmIR=1 \
    --feature:System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=false \
    --codegenopt:MaxLlvmModuleCount="$modules" --codegenopt:LlvmExceptionHandlingModel=emulated \
    --export-unmanaged-entrypoints --generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN \
    --directpinvoke:__Internal --directpinvoke:libSystem.Native --initassembly:System.Private.CoreLib --Os \
    "${reflection[@]}" --resilient \
    --feature:System.Globalization.Invariant=true --feature:System.Resources.UseSystemResourceKeys=true \
    --feature:System.Diagnostics.Tracing.EventSource.IsSupported=false \
    --feature:System.Diagnostics.Tracing.EventSource.EnableActivityTracking=false \
    --feature:System.Diagnostics.Debugger.IsSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false \
    --feature:System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled=false \
    --feature:System.Reflection.Metadata.MetadataUpdater.IsSupported=false --feature:System.StartupHookProvider.IsSupported=false \
    --feature:System.Runtime.InteropServices.BuiltInComInterop.IsSupported=false \
    --feature:System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization=false -o:"$out/app.o"
