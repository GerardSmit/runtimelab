#!/usr/bin/env bash
# Builds the NativeAOT-LLVM runtime for an embedded platform and lays out the SDK in
# artifacts/bin/coreclr/<os>.<arch>.Release/aotsdk. The managed libraries are the linux ones of the embedded platform's
# architecture, built with the offsets of the embedded platform runtime, in the artifacts of this repository or in
# MANAGED_ARTIFACTS. The embedded platforms take System.Security.Cryptography from the browser build of this repository
# instead: managed hashes and RandomNumberGenerator through System.Native, where the Unix build would load OpenSSL
# at run time.
#
# Each embedded platform has an eng/embedded/<os>/env.sh that this script sources. It checks and exports the embedded
# platform's SDK environment and may set EMBEDDED_ARCH (the runtime's architecture), MANAGED_ARCH and MANAGED_RID (the
# linux build that the managed libraries come from); all three default to arm and linux-arm. EMBEDDED_BYTE_ORDER is big
# for a big-endian embedded platform, whose managed libraries are built with IsBigEndian, and little by default.
# EMBEDDED_TLS is true for an embedded platform with TLS, which takes System.Security.Cryptography and System.Net.Security
# from builds with UseMbedTls. The script may also define embedded_post_install, which is called with the SDK directory after the layout is complete.
#
# clang and the LLVM tools come from LLVM_BIN, or else from the PATH. JOBS sets the number of compile jobs.
# FRAMEWORK_ARTIFACTS can point at the artifacts directory of a tree that built the framework assemblies: a
# big-endian build only changes CoreLib and the runtime's private libraries, so a tree that builds only those
# (clr.nativeaotlibs) can take the framework of a little-endian build.
#
# With --runtime-only, the script stops once the runtime is built and installed, without the managed libraries.
# The build-only CI jobs (.github/workflows/nativeaot-llvm-embedded.yml) use it, in the container image that
# EMBEDDED_CI_IMAGE names in the embedded platform's env.sh. With --managed-only, it adds the managed libraries to a
# runtime that an earlier --runtime-only run built, without the embedded platform's SDK; the CI jobs that pack the SDKs
# of a release use it. env.sh still wants its variables to be set then, to any value.
#
# Usage: build-embedded-sdk.sh <os> [--runtime-only | --managed-only]
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
platforms="$repo/eng/embedded"
os="${1:-}"
mode="${2:-}"
if [[ -z "$os" || ! -f "$platforms/$os/env.sh" ]]; then
  available="$(cd "$platforms" && for d in */; do [[ -f "$d/env.sh" ]] && printf '%s ' "${d%/}"; done)"
  echo "usage: $0 <os> [--runtime-only | --managed-only]   (available: ${available:-none})" >&2
  exit 1
fi

EMBEDDED_ARCH=arm
EMBEDDED_BYTE_ORDER=little
EMBEDDED_TLS=false
MANAGED_ARCH=
MANAGED_RID=
# shellcheck source=/dev/null
source "$platforms/$os/env.sh"
if [[ "$EMBEDDED_BYTE_ORDER" != little && "$EMBEDDED_BYTE_ORDER" != big ]]; then
  echo "error: EMBEDDED_BYTE_ORDER in $os/env.sh must be little or big." >&2
  exit 1
fi
MANAGED_ARCH="${MANAGED_ARCH:-$EMBEDDED_ARCH}"
MANAGED_RID="${MANAGED_RID:-linux-$MANAGED_ARCH}"

if [[ -n "${LLVM_BIN:-}" ]]; then
  llvm_bin="$LLVM_BIN"
elif clang="$(command -v clang)"; then
  llvm_bin="$(dirname "$clang")"
else
  echo "error: clang was not found. Set LLVM_BIN to the directory of clang and the LLVM tools." >&2
  exit 1
fi
if [[ -z "${JOBS:-}" ]]; then
  JOBS="$(nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4)"
fi
# The build finds llvm-ar and the other binutils on the path.
export PATH="$llvm_bin:$PATH" CC="$llvm_bin/clang" CXX="$llvm_bin/clang++"
export __CMakeBinDir="$repo/artifacts/bin/coreclr/$os.$EMBEDDED_ARCH.Release"

obj="$repo/artifacts/obj/coreclr/$os.$EMBEDDED_ARCH.Release"
sdk="$__CMakeBinDir/aotsdk"
managed="${MANAGED_ARTIFACTS:-$repo/artifacts}"
compact=${NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS:-OFF}
case "$compact" in
  ON|OFF) ;;
  *) echo "error: NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS must be ON or OFF" >&2; exit 1 ;;
esac
offsets="$obj/nativeaot/Runtime/Llvm/AsmOffsets.cs"
private_libs="$managed/bin/coreclr/linux.$MANAGED_ARCH.Release/aotsdk/llvm"
framework="${FRAMEWORK_ARTIFACTS:-$managed}/bin/microsoft.netcore.app.runtime.$MANAGED_RID/Release/runtimes/$MANAGED_RID/lib/net11.0"
crypto_project="src/libraries/System.Security.Cryptography/src/System.Security.Cryptography.csproj"
crypto="$repo/artifacts/bin/System.Security.Cryptography/Release/net11.0-browser/System.Security.Cryptography.dll"
security="$repo/artifacts/bin/System.Net.Security/Release/net11.0-linux/System.Net.Security.dll"
tls_property=
if [[ "$EMBEDDED_TLS" == true ]]; then
  tls_property=" -p:UseMbedTls=true"
fi

if [[ "$mode" != "--managed-only" ]]; then
  mkdir -p "$repo/artifacts/obj"
  "$repo/eng/native/version/copy_version_files.sh"
  embedded_options=()
  # Per-console settings: each toolchain file in eng/native/embedded sets its defaults. An environment variable of
  # the same name overrides one; an unset variable returns to the toolchain default when reusing an output directory.
  # Keep the GC window and segment sizes in sync with the console's linker script.
  settings=(THREAD_STACK_SIZE_KB SHADOW_STACK_SIZE_KB THREADPOOL_MIN THREADPOOL_MAX MULTICORE STREAM_COPY_BUFFER_SIZE
            GC_SOH_SIZE_KB GC_LOH_SIZE_KB GC_POH_SIZE_KB GC_GROWTH_SIZE_KB GC_WINDOW_SIZE_KB
            GC_SINGLE_NURSERY GC_IDLE_COLLECTION GC_IDLE_PERCENT GC_DEFER_GEN0_CHECK)
  for setting in "${settings[@]}"; do
    option=NAOT_EMBEDDED_$setting
    if [[ -n ${!option:-} ]]; then
      embedded_options+=("-D$option=${!option}")
    else
      embedded_options+=("-U$option")
    fi
  done
  if [[ "$os" == nds ]]; then
    for option in NAOT_NDS_STW_GC NAOT_NDS_SWEEP_LOH NAOT_NDS_INTEGER_IO NAOT_NDS_LTO NAOT_NDS_RUNTIME_OZ NAOT_NDS_RUNTIME_THUMB; do
      embedded_options+=("-D$option=${!option:-OFF}")
    done
  fi
  "$repo/eng/native/gen-buildsys.sh" "$repo/src/coreclr" "$obj" "$EMBEDDED_ARCH" "$os" default Release ninja -DCLR_CMAKE_BUILD_LLVM_RUNTIME=1 -DNAOT_EMBEDDED_COMPACT_OBJECT_HEADERS="$compact" "${embedded_options[@]}"
  ninja -C "$obj" -j "$JOBS" nativeaot
  cmake --install "$obj" --component nativeaot
  if [[ "$os" == nds ]]; then
    cp "$obj/embedded-threads.txt" "$sdk/"
  fi
  # The ILC substitution for NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE, read by the console targets of the MSBuild SDK.
  rm -f "$sdk/stream-buffers.xml"
  if [[ -f "$obj/stream-buffers.xml" ]]; then
    cp "$obj/stream-buffers.xml" "$sdk/"
  fi
  if declare -F embedded_post_install >/dev/null; then
    embedded_post_install "$sdk"
  fi
fi

# Check the actual generated layout even when reusing an existing runtime.
if [[ ! -s "$offsets" ]]; then
  echo "error: missing runtime offsets at $offsets" >&2
  exit 1
fi
runtime_compact=OFF
if grep -q 'const bool CompactObjectHeaders = true;' "$offsets"; then
  runtime_compact=ON
fi
if [[ "$compact" != "$runtime_compact" ]]; then
  echo "error: $os runtime has compact headers $runtime_compact, requested $compact. Rebuild the runtime." >&2
  exit 1
fi
if [[ "$mode" == "--runtime-only" ]]; then
  exit 0
fi

# The managed libraries must be built with the offsets of this runtime. NativeAotLlvmAsmOffsets points the
# System.Private.CoreLib build at them, so that the offsets of a regular linux build are left alone.
managed_build="/p:NativeAotLlvmCompactObjectHeaders=$compact -a $MANAGED_ARCH -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$offsets"
if [[ "$EMBEDDED_BYTE_ORDER" == big ]]; then
  managed_build="$managed_build /p:IsBigEndian=true"
fi
# The libraries of every embedded platform, and of a little-endian and a big-endian build, are in one directory. The
# build of CoreLib stamps it with its byte order and the hash of the offsets it was compiled with
# (src/coreclr/nativeaot/System.Private.CoreLib/src/LlvmFlavor.targets), and the stamp must be that of this embedded
# platform.
flavor_value()
{
  sed -n "s/^$1=//p" "$private_libs/.nativeaot-flavor" 2>/dev/null | tr -d '\r'
}
if command -v sha256sum >/dev/null; then
  offsets_hash="$(sha256sum "$offsets" | cut -d' ' -f1)"
else
  offsets_hash="$(shasum -a 256 "$offsets" | cut -d' ' -f1)"
fi
rebuild_hint()
{
  echo "Build them from $repo:" >&2
  echo "./build.sh clr.nativeaotlibs $managed_build" >&2
  echo "./build.sh libs.sfx $managed_build" >&2
}
if [[ ! -f "$private_libs/System.Private.CoreLib.dll" || ! -f "$private_libs/.nativeaot-flavor" ]]; then
  echo "error: $private_libs has no managed libraries built for the embedded platforms (or they predate the .nativeaot-flavor stamp)." >&2
  rebuild_hint
  exit 1
fi
managed_compact="$(flavor_value compact)"
if [[ "$compact" != "${managed_compact:-OFF}" ]]; then
  echo "error: $os needs managed libraries built with compact headers $compact." >&2
  exit 1
fi
if [[ "$(flavor_value byteorder)" != "$EMBEDDED_BYTE_ORDER" ]]; then
  echo "error: $os needs $EMBEDDED_BYTE_ORDER-endian managed libraries, but $private_libs has $(flavor_value byteorder)-endian ones." >&2
  echo "The libraries of every byte order are built into the same directory, so build them again for $os." >&2
  rebuild_hint
  exit 1
fi
if [[ "$(flavor_value asmoffsets)" != "$offsets_hash" ]]; then
  echo "error: the managed libraries were not built with the offsets of this runtime ($offsets)." >&2
  rebuild_hint
  exit 1
fi
if [[ ! -f "$framework/System.Runtime.dll" ]]; then
  echo "error: $framework has no framework assemblies. Build the libs.sfx subset first (see above), or set" >&2
  echo "FRAMEWORK_ARTIFACTS to the artifacts of a tree that built them." >&2
  exit 1
fi

if [[ ! -f "$crypto" ]]; then
  echo "error: build the browser System.Security.Cryptography first:" >&2
  echo "./dotnet.sh build $crypto_project -c Release -f net11.0-browser -p:TargetOS=browser -p:TargetArchitecture=wasm -p:RuntimeFlavor=CoreCLR$tls_property" >&2
  exit 1
fi
if [[ "$EMBEDDED_TLS" == true ]] && ! { grep -qs SystemNative_TlsCreate "$security" && grep -q SystemNative_TlsVerifyChain "$crypto"; }; then
  echo "error: build System.Security.Cryptography and System.Net.Security with Mbed TLS first:" >&2
  echo "./dotnet.sh build $crypto_project -c Release -f net11.0-browser -p:TargetOS=browser -p:TargetArchitecture=wasm -p:RuntimeFlavor=CoreCLR$tls_property" >&2
  echo "./dotnet.sh build src/libraries/System.Net.Security/src/System.Net.Security.csproj -c Release -f net11.0-linux -p:TargetOS=linux -p:TargetArchitecture=$MANAGED_ARCH -p:RuntimeFlavor=CoreCLR$tls_property" >&2
  exit 1
fi

rm -rf "$sdk/llvm" "$sdk/framework"
mkdir -p "$sdk/llvm" "$sdk/framework"
cp "$private_libs"/*.dll "$private_libs/.nativeaot-flavor" "$sdk/llvm/"
cp "$framework"/*.dll "$sdk/framework/"
cp "$crypto" "$sdk/framework/"
if [[ "$EMBEDDED_TLS" == true ]]; then
  cp "$security" "$sdk/framework/"
fi
