#!/usr/bin/env bash
# Builds the platform library of Windows CE (eng/embedded/wince/sdk) and gathers what a program is linked with in one
# directory: the library, the PE header, the linker script, and newlib and the helpers of GCC for ARMv4T. Linking a
# program then only needs ld.lld and llvm-objcopy.
#
# clang and llvm-ar come from LLVM_BIN, or else from the PATH.
#
# Usage: build-sdk.sh <output directory>
set -euo pipefail

source="$(cd "$(dirname "$0")/sdk" && pwd -P)"
mkdir -p "${1:?expected the output directory}"
output="$(cd "$1" && pwd -P)"
bin="${LLVM_BIN:+$LLVM_BIN/}"
newlib="${WINCE_NEWLIB:-/usr/lib/arm-none-eabi}"
if [[ ! -f "$newlib/lib/libc.a" ]] || ! libgcc="$(arm-none-eabi-gcc -print-libgcc-file-name)"; then
  echo "error: install gcc-arm-none-eabi and libnewlib-arm-none-eabi." >&2
  exit 1
fi

flags=(--target=armv4t-none-eabi -marm -mcpu=arm920t -mfloat-abi=soft -mtp=soft -O2 -Wall -Werror -fno-builtin
       -Wno-atomic-alignment -ffunction-sections -fdata-sections -isystem "$source/include" -isystem "$newlib/include"
       -D_POSIX_THREADS -D_UNIX98_THREAD_MUTEX_ATTRIBUTES -D_POSIX_TIMERS
       -D_POSIX_MONOTONIC_CLOCK=200112L -D_POSIX_CLOCK_SELECTION=200112L)
objects=()
for file in start.S start.c pthread.c posix.c atomic.c; do
  "${bin}clang" "${flags[@]}" -c "$source/$file" -o "$output/$file.o"
  objects+=("$output/$file.o")
done
rm -f "$output/libwince.a"
"${bin}llvm-ar" rcs "$output/libwince.a" "${objects[@]}"
rm -f "${objects[@]}"
"${bin}clang" "${flags[@]}" -c "$source/pe-header.S" -o "$output/pe-header.o"
cp "$source/wince.ld" "$newlib/lib/libc.a" "$newlib/lib/libm.a" "$libgcc" "$output/"
# Without the debug information, which has most of their size.
"${bin}llvm-strip" --strip-debug "$output/libc.a" "$output/libm.a" "$output/libgcc.a"

# The headers for C code of an app, without those of C++, and the licenses of newlib and libgcc.
rm -rf "$output/include" "$output/licenses"
mkdir -p "$output/include/sys" "$output/licenses"
tar -C "$newlib/include" --exclude=./c++ -chf - . | tar -C "$output/include" -xf -
cp "$source/wince.h" "$output/include/"
cp "$source/include/sys/dirent.h" "$output/include/sys/"
for package in libnewlib-dev gcc-arm-none-eabi; do
  cp -L "/usr/share/doc/$package/copyright" "$output/licenses/$package.txt"
done
