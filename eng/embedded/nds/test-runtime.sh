#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Tests the runtime libraries of the Nintendo DS SDK with devkitARM. Nothing here runs on a DS or in an emulator;
# eng/embedded/emulator/test-smoke.sh runs test programs in melonDS.
#
# Checks that every object of the runtime libraries is ARMv5TE code with software floating point (the ARM946E-S has
# no VFP and no Thumb-2), that the GC memory budget fits the 4 MiB of main RAM, and that a program links against the
# libraries and becomes a ROM. eng/embedded/build-embedded-sdk.sh builds the libraries; the CI job calls this after it.
#
# DEVKITPRO says where devkitPro is. The runtime build directory is artifacts/obj/coreclr/nds.arm.Release.
#
# Usage: test-runtime.sh [SDK directory]
set -euo pipefail

repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
sdk="${1:-$repo/artifacts/bin/coreclr/nds.arm.Release/aotsdk}"
obj="${NDS_OBJ:-$repo/artifacts/obj/coreclr/nds.arm.Release}"
if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
devkitarm="${DEVKITARM:-$DEVKITPRO/devkitARM}"
if [[ ! -f "$sdk/libaotminipal.a" ]]; then
  echo "error: $sdk has no libaotminipal.a. Build the SDK first: eng/embedded/build-embedded-sdk.sh nds --runtime-only" >&2
  exit 1
fi
export PATH="$devkitarm/bin:$DEVKITPRO/tools/bin:$PATH"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failures=0
fail()
{
  echo "FAIL $1" >&2
  failures=$((failures + 1))
}

# The ARM attributes of every member of the runtime libraries.
checked=0
for library in "$sdk"/lib*.a; do
  name="$(basename "$library")"
  mkdir -p "$work/members"
  rm -f "$work/members"/*
  (cd "$work/members" && arm-none-eabi-ar x "$library")
  for member in "$work/members"/*.o "$work/members"/*.obj; do
    [[ -e "$member" ]] || continue
    attributes="$(arm-none-eabi-readelf -A "$member")"
    # A member without attributes is an empty translation unit or data only.
    [[ -n "$attributes" ]] || continue
    checked=$((checked + 1))
    if ! grep -Eq 'Tag_CPU_arch: v5TE' <<< "$attributes"; then
      fail "$name($(basename "$member")) is not ARMv5TE"
    fi
    if grep -Eq 'Tag_FP_arch|Tag_VFP_args: VFP registers|Tag_THUMB_ISA_use: Thumb-2' <<< "$attributes"; then
      fail "$name($(basename "$member")) uses VFP or Thumb-2, which the ARM946E-S does not have"
    fi
  done
done
if [[ "$checked" == 0 ]]; then
  fail "no object of the runtime libraries has ARM attributes"
fi

# The memory budget: the initial segments and the program fit the 4 MiB, in the numbers that the runtime was built with.
setting()
{
  local value
  value="$(sed -n "s/^NAOT_EMBEDDED_GC_$1_SIZE_KB:[A-Z]*=//p" "$obj/CMakeCache.txt")"
  if [[ ! "$value" =~ ^[0-9]+$ ]]; then
    fail "NAOT_EMBEDDED_GC_$1_SIZE_KB is not in $obj/CMakeCache.txt"
    value=0
  fi
  echo "$value"
}
soh="$(setting SOH)"; loh="$(setting LOH)"; poh="$(setting POH)"; growth="$(setting GROWTH)"; window="$(setting WINDOW)"
initial=$((soh + loh + poh))
if [[ "$window" -ge 4096 ]]; then fail "the memory window of $window KiB leaves no room for the program in 4 MiB"; fi
if [[ "$initial" -ge "$window" ]]; then fail "the initial segments of $initial KiB do not fit in the window of $window KiB"; fi
if [[ $((initial + growth)) -gt "$window" ]]; then
  echo "note: the SOH cannot grow by $growth KiB inside the window of $window KiB until the initial segments are freed" >&2
fi

# A program links against the libraries and becomes a ROM.
cat > "$work/main.cpp" <<'CPP'
extern "C" int nds_probe(int seed);
int main() { return nds_probe(13); }
CPP
arm-none-eabi-g++ -marm -mcpu=arm946e-s -mfloat-abi=soft -D__NDS__ -DARM9 -I"$DEVKITPRO/libnds/include" \
  -I"$DEVKITPRO/calico/include" -c "$work/main.cpp" -o "$work/main.o"
for library in libRuntime.Llvm.a libEmulatedExceptionHandling.a libstandalonegc-disabled.Llvm.a libSystem.Native.a libaotminipal.a; do
  [[ -f "$sdk/$library" ]] || fail "$sdk has no $library"
done
# Without the managed code nds_probe is undefined, and everything else must resolve.
if ! arm-none-eabi-g++ -mcpu=arm946e-s -mfloat-abi=soft -marm -specs="$DEVKITPRO/calico/share/ds9.specs" \
    -Wl,--no-enum-size-warning -L"$DEVKITPRO/libnds/lib" -L"$DEVKITPRO/calico/lib" -L"$sdk" "$work/main.o" \
    -Wl,--start-group -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm -lSystem.Native -laotminipal \
    -lnds9 -lcalico_ds9 -lm -Wl,--end-group -o "$work/smoke.elf" > "$work/link.log" 2>&1; then
  undefined="$(grep -o "undefined reference to \`[^']*'" "$work/link.log" | sort -u | grep -v nds_probe || true)"
  if [[ -n "$undefined" ]]; then
    echo "$undefined" >&2
    fail "the runtime libraries do not link on the DS"
  elif ! grep -q "undefined reference to \`nds_probe'" "$work/link.log"; then
    cat "$work/link.log" >&2
    fail "the runtime libraries do not link on the DS"
  fi
fi

if [[ "$failures" != 0 ]]; then
  exit 1
fi
echo "PASS $checked ARMv5TE runtime objects, GC budget ${initial} KiB in a ${window} KiB window"
