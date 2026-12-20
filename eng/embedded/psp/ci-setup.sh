#!/usr/bin/env bash
# Sets up the pspdev container (Alpine) of the build-only CI job for the PSP, in place of the default setup of
# .github/workflows/nativeaot-llvm-embedded.yml: installs clang and the tools, and builds the o32 sysroot, which
# the runtime builds against. The sysroot goes to EMBEDDED_CI_DIR/psp-o32, the directory that the workflow caches,
# and is only built if the cache did not have it. The job's environment gets LLVM_BIN, PSPDEV and PSP_O32.
#
# LLVM_VERSION is the LLVM version of the clang to install (22 by default).
set -euo pipefail

repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
llvm="${LLVM_VERSION:-22}"
sysroot="${EMBEDDED_CI_DIR:?set EMBEDDED_CI_DIR to the directory that holds the setup}/psp-o32"
export PSPDEV="${PSPDEV:-/usr/local/pspdev}"

apk add --no-cache "clang$llvm" "llvm$llvm-dev" lld cmake ninja python3 perl curl xz tar coreutils git bash \
  make findutils diffutils linux-headers autoconf automake m4 libtool build-base zlib-dev zstd-dev
llvm_bin="/usr/lib/llvm$llvm/bin"

if [[ ! -f "$sysroot/.complete" ]]; then
  rm -rf "$sysroot"
  PSPDEV="${PSPDEV:-/usr/local/pspdev}" LLVM_BIN="$llvm_bin" JOBS="$(nproc)" \
    "$repo/eng/embedded/psp/build-o32-sysroot.sh" "$sysroot"
  # The sources and build directories are not needed to build against the sysroot.
  rm -rf "$sysroot/build"
  touch "$sysroot/.complete"
fi

if [[ -n "${GITHUB_ENV:-}" ]]; then
  {
    echo "LLVM_BIN=$llvm_bin"
    echo "PSPDEV=$PSPDEV"
    echo "PSP_O32=$sysroot"
  } >> "$GITHUB_ENV"
fi
