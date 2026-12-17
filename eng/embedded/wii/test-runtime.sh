#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Tests the runtime libraries of the Wii SDK with devkitPPC. Nothing here runs on a Wii or in Dolphin.
#
# The atomics test (src/tests/nativeaot/Embedded/Wii/atomics8.c) is compiled for the Broadway, where clang calls library
# functions for 64-bit atomics (the Interlocked operations on long). It checks that the object calls every one of
# them, that it does not link without the runtime's libaotminipal.a (so that devkitPPC has none of its own), and that
# it links with it, with the functions defined weakly by the runtime. eng/embedded/build-embedded-sdk.sh builds the
# libraries; the CI job calls this after it.
#
# clang and the LLVM tools come from LLVM_BIN, or else from the PATH. DEVKITPRO says where devkitPro is.
#
# Usage: test-runtime.sh [SDK directory]
set -euo pipefail

repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
sdk="${1:-$repo/artifacts/bin/coreclr/wii.arm.Release/aotsdk}"
if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
devkitppc="${DEVKITPPC:-$DEVKITPRO/devkitPPC}"
if [[ ! -f "$sdk/libaotminipal.a" ]]; then
  echo "error: $sdk has no libaotminipal.a. Build the SDK first: eng/embedded/build-embedded-sdk.sh wii --runtime-only" >&2
  exit 1
fi
if [[ -n "${LLVM_BIN:-}" ]]; then
  llvm_bin="$LLVM_BIN"
elif clang="$(command -v clang)"; then
  llvm_bin="$(dirname "$clang")"
else
  echo "error: clang was not found. Set LLVM_BIN to the directory of clang and the LLVM tools." >&2
  exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
source="$repo/src/tests/nativeaot/Embedded/Wii/atomics8.c"
failures=0
fail()
{
  echo "FAIL $1" >&2
  failures=$((failures + 1))
}

"$llvm_bin/clang" --target=powerpc-unknown-eabi -mcpu=750 -mhard-float -O2 -Wall -Werror \
  -Wno-atomic-alignment -Wno-sync-fetch-and-nand-semantics-changed \
  --sysroot="$devkitppc/powerpc-eabi" -c "$source" -o "$work/atomics8.o"

# The object calls each of these.
undefined="$("$llvm_bin/llvm-nm" --undefined-only "$work/atomics8.o" | awk '{print $NF}' | sort -u)"
required="load store exchange compare_exchange fetch_add fetch_sub fetch_and fetch_or fetch_xor fetch_nand"
for operation in $required; do
  if ! grep -qx "__atomic_${operation}_8" <<< "$undefined"; then
    fail "the test does not call __atomic_${operation}_8, so it does not test it"
  fi
done
# And no other atomic library function, which the runtime would have to define as well.
for symbol in $(grep -E '^__(atomic|sync)_' <<< "$undefined"); do
  known=0
  for operation in $required; do
    [[ "$symbol" == "__atomic_${operation}_8" ]] && known=1
  done
  [[ "$known" == 1 ]] || fail "the test calls $symbol, which this script does not know"
done

link()
{
  "$devkitppc/bin/powerpc-eabi-gcc" -specs="$DEVKITPRO/libogc/share/rvl.specs" -mrvl -mcpu=750 -meabi -mhard-float \
    -L"$DEVKITPRO/libogc/lib/wii" "$work/atomics8.o" "$@" -logc -lm -o "$work/atomics8.elf"
}

# Without the runtime, devkitPPC has no 64-bit atomics.
if link > "$work/link-without.log" 2>&1; then
  fail "atomics8 links without libaotminipal.a: devkitPPC has its own 64-bit atomics now, and the runtime's are redundant"
fi

# With it, everything links, and the functions come from the runtime, weak so that a host can define its own.
if ! link "$sdk/libaotminipal.a" > "$work/link.log" 2>&1; then
  cat "$work/link.log" >&2
  fail "atomics8 does not link with libaotminipal.a"
else
  # Not piped into grep -q, which exits at the first match and can fail llvm-nm, and with pipefail the check.
  symbols="$("$llvm_bin/llvm-nm" "$work/atomics8.elf")"
  for operation in $required; do
    if ! grep -Eq "^[0-9a-f]+ W __atomic_${operation}_8$" <<< "$symbols"; then
      fail "__atomic_${operation}_8 is not a weak definition in the linked program"
    fi
  done
fi

if [[ "$failures" != 0 ]]; then
  exit 1
fi
echo "PASS atomics8 links against libaotminipal.a"
bash "$repo/eng/embedded/test-powerpc.sh" wii "$sdk"
