#!/usr/bin/env bash
# Source this file before both SDK and probe builds. Reset every experiment
# so selecting a new profile never inherits a switch from the previous one.
export NAOT_NDS_STW_GC=OFF NAOT_NDS_SWEEP_LOH=OFF NAOT_NDS_INTEGER_IO=OFF
export NAOT_NDS_LTO=OFF NAOT_NDS_RUNTIME_OZ=OFF NAOT_NDS_RUNTIME_THUMB=OFF
export NAOT_NDS_OZ=OFF NAOT_NDS_THUMB=OFF NAOT_NDS_TRIM=OFF

case "${1:-}" in
    base) ;;
    stw) NAOT_NDS_STW_GC=ON ;;
    sweep) NAOT_NDS_SWEEP_LOH=ON ;;
    io) NAOT_NDS_INTEGER_IO=ON ;;
    lto) NAOT_NDS_LTO=ON ;;
    noz) NAOT_NDS_RUNTIME_OZ=ON ;;
    nthumb) NAOT_NDS_RUNTIME_THUMB=ON ;;
    oz) NAOT_NDS_OZ=ON ;;
    thumb) NAOT_NDS_THUMB=ON ;;
    trim) NAOT_NDS_TRIM=ON ;;
    balanced|size|min|all)
        NAOT_NDS_STW_GC=ON
        NAOT_NDS_INTEGER_IO=ON
        NAOT_NDS_THUMB=ON
        if [[ $1 != balanced ]]; then
            NAOT_NDS_RUNTIME_OZ=ON
            NAOT_NDS_RUNTIME_THUMB=ON
            NAOT_NDS_OZ=ON
        fi
        if [[ $1 == min || $1 == all ]]; then
            NAOT_NDS_SWEEP_LOH=ON
            NAOT_NDS_TRIM=ON
        fi
        if [[ $1 == all ]]; then NAOT_NDS_LTO=ON; fi
        ;;
    *) echo "Unknown DS profile: ${1:-}" >&2; return 1 ;;
esac
