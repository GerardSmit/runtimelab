#!/usr/bin/env bash
# Link a native program against the installed SDK, including the console PAL.
set -euo pipefail
os="$1"
repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
sdk="${2:-$repo/artifacts/bin/coreclr/$os.arm.Release/aotsdk}"
sdk="$(cd "$sdk" && pwd -P)"
export PATH="${DEVKITPPC:-$DEVKITPRO/devkitPPC}/bin:$DEVKITPRO/tools/bin:$PATH"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
case "$os" in
  wii) flags=(-mrvl -L"$DEVKITPRO/libogc/lib/wii" -logc) ;;
  gamecube) flags=(-mogc -L"$DEVKITPRO/libogc/lib/cube" -logc) ;;
  wiiu) flags=(-specs="$DEVKITPRO/wut/share/wut.specs" -L"$DEVKITPRO/wut/lib" -lwut) ;;
  *) exit 2 ;;
esac
powerpc-eabi-g++ -mcpu=750 -meabi -mhard-float -c "$repo/src/tests/nativeaot/Embedded/Wii/PowerPC.cpp" -o main.o
powerpc-eabi-gcc -mcpu=750 -meabi -mhard-float -o smoke.elf main.o -L"$sdk" \
  -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm -lSystem.Native \
  -laotminipal -lstdc++compat "${flags[@]}" -lm
powerpc-eabi-objdump -d -Mgekko smoke.elf > smoke.asm
for op in ps_add ps_sub ps_mul; do
  grep -qw "$op" smoke.asm
done
if [[ "$os" == wiiu ]]; then
  # elf2rpl rejects the empty stack note emitted by clang.
  powerpc-eabi-objcopy -R .note.GNU-stack smoke.elf clean.elf
  elf2rpl clean.elf smoke.rpx
  test -s smoke.rpx
else
  elf2dol smoke.elf smoke.dol
  test -s smoke.dol
fi
