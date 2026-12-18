#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd -P)
cd "${OUT:-$PWD/artifacts/coprocessor/nds}"
export PATH="$DEVKITARM/bin:$DEVKITPRO/tools/bin:$PATH"
sdk=$DEVKITPRO/calico
flags=(-Os -D__NDS__ -mthumb -mfloat-abi=soft -I"$sdk/include" -L"$sdk/lib")
arm-none-eabi-gcc "${flags[@]}" -DARM7 -mcpu=arm7tdmi -specs="$sdk/share/ds7.specs" \
    "$here/dispatch.c" mix.o -lcalico_ds7 -Wl,-Map,service.map -o service.elf
arm-none-eabi-gcc "${flags[@]}" -DARM9 -mcpu=arm946e-s -specs="$sdk/share/ds9.specs" \
    "$here/dispatch.c" -lcalico_ds9 -Wl,-Map,app.map -o app.elf
validator="$here/../../../validate-instructions.py"
flags=()
if [[ ${ISA_STRICT:-OFF} == ON ]]; then flags+=(--strict); fi
python3 "$validator" "${flags[@]}" --json service.isa.json nds-service mix.o service.elf
python3 "$validator" "${flags[@]}" --json app.isa.json nds app.elf
ndstool -c app.nds -9 app.elf -7 service.elf
