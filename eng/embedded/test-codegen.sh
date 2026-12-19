#!/usr/bin/env bash
# Check managed SIMD, GC polling and volatile reads without linking or booting a console.
set -euo pipefail

os=${1:?expected a console name}
smoke=${2:?expected the managed Smoke.dll}
shift 2
case "$os" in
    wii|gamecube|wiiu) arch=powerpc; format=elf32-powerpc ;;
    psp) arch=mipsel; format=elf32-mips ;;
    nds|horizon|vita) arch=arm; format=elf32-littlearm ;;
    *) echo "Unknown console: $os" >&2; exit 1 ;;
esac

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
compiler=("${ILC:-ilc}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
flags=("$smoke" "$@" --targetos:linux --targetarch:"$arch" --codegen:llvm
    --codegenopt:LlvmConsole="$os" --codegenopt:JitVerifyLlvmIR=1
    --nativelib)
assembly=$(basename "$smoke" .dll)
method=Check
case "$os" in
    gamecube|wii|wiiu) method=Transform ;;
esac
if [[ $os == wiiu ]]; then
    flags+=(--codegenopt:LlvmPpcDisableCrBits=1)
fi

for mode in native bitcode; do
    "${compiler[@]}" "${flags[@]}" -O --singlemethodtypename:"EmbeddedSmoke.Simd, $assembly" \
        --singlemethodname:"$method" --codegenopt:ObjectWriter="$mode" -o:"$work/$mode.o"
    methods=0
    data=0
    while IFS= read -r file; do
        [[ -s "$file" ]]
        if [[ "$mode" == native ]]; then
            llvm-readobj --file-header "$file" > "$work/header"
            grep -F "Format: $format" "$work/header"
        else
            llvm-dis "$file" -o "$work/module.ll"
            grep -F 'target triple =' "$work/module.ll"
        fi
        if [[ "$file" == *.data.* ]]; then
            data=1
            continue
        fi
        methods=1
        if [[ "$mode" == native ]]; then
            case "$os" in
                nds)
                    llvm-readobj --arch-specific "$file" > "$work/attrs"
                    grep -qi 'arm946e-s' "$work/attrs" ;;
                horizon)
                    llvm-objdump -d --mcpu=mpcore "$file" > "$work/asm"
                    for op in uadd8 usub8 uadd16 usub16; do grep -qw "$op" "$work/asm"; done ;;
                vita)
                    llvm-objdump -d --triple=thumbv7-none-eabihf --mcpu=cortex-a9 "$file" > "$work/asm"
                    for op in vadd vsub vmul; do grep -Fq "$op.f32" "$work/asm"; done ;;
                gamecube|wii|wiiu)
                    # LLVM disassembles Gekko words as AltiVec. Match the primary
                    # and extended opcodes for both halves of ps_mul/add/sub.
                    llvm-objdump -dr "$file" > "$work/asm"
                    for op in '[37bf]2' '2a' '28'; do
                        [[ $(grep -Ec "^[[:space:]]*[0-9a-f]+: 1[0-3] .. .. $op " "$work/asm") -eq 2 ]]
                    done
                    grep -qw fadds "$work/asm" # unaligned fallback
                    if grep -q RhpSimd "$work/asm"; then exit 1; fi ;;
                psp)
                    llvm-nm -u "$file" > "$work/symbols"
                    for op in Add Subtract Multiply; do grep -qw "RhpSimd${op}Single" "$work/symbols"; done ;;
            esac
        fi
    done < "$work/$mode.results.txt"
    (( methods && data ))
done

if [[ $arch == powerpc ]]; then
    # Only the estimate API permits fusing the multiply and add. Expect
    # ps_madd on both pairs, with scalar fmadds on the unaligned path.
    "${compiler[@]}" "${flags[@]}" -O --singlemethodtypename:"EmbeddedSmoke.Simd, $assembly" \
        --singlemethodname:MultiplyAdd --codegenopt:ObjectWriter=native -o:"$work/estimate.o"
    while IFS= read -r file; do
        [[ "$file" == *.data.* ]] || llvm-objdump -dr "$file"
    done < "$work/estimate.results.txt" > "$work/estimate.asm"
    [[ $(grep -Ec '^[[:space:]]*[0-9a-f]+: 1[0-3] .. .. [37bf]a ' "$work/estimate.asm") -eq 2 ]]
    grep -qw fmadds "$work/estimate.asm"
fi

# Stock 3dsxtool requires word-aligned call relocations. Check both direct
# Thumb BL and ARM calls that the linker can convert to BLX without a veneer.
if [[ $os == horizon ]]; then
    for caller in ThumbCaller ArmCaller; do
        "${compiler[@]}" "${flags[@]}" --Os --singlemethodtypename:"EmbeddedSmoke.Motion, $assembly" \
            --singlemethodname:"$caller" --codegenopt:ObjectWriter=native --codegenopt:LlvmHorizonThumb=1 \
            --codegenopt:LlvmConsoleOz=1 -o:"$work/$caller.o"
        while IFS= read -r file; do
            [[ "$file" == *.data.* ]] || llvm-readobj --relocations "$file"
        done < "$work/$caller.results.txt" > "$work/$caller.relocs"
    done
    grep -Eq 'R_ARM_THM_CALL .*__Advance' "$work/ThumbCaller.relocs"
    if grep -E '0x[[:xdigit:]]*[1235679aAbBdDeEfF] R_ARM_THM_CALL' "$work/"*Caller.relocs; then
        echo "Unaligned 3DS Thumb call" >&2
        exit 1
    fi
    grep -Eq 'R_ARM_CALL .*__ThumbCaller' "$work/ArmCaller.relocs"
    if grep -w R_ARM_JUMP24 "$work/"*Caller.relocs; then
        echo "Unexpected 3DS interworking relocation" >&2
        exit 1
    fi
fi

# Check an integer loop in the size-oriented configuration used by games.
# Its only volatile access is the runtime's GC trap probe.
if [[ $os == nds ]]; then
    flags+=(--codegenopt:LlvmNdsThumb=1 --codegenopt:LlvmConsoleOz=1)
fi
"${compiler[@]}" "${flags[@]}" --Os --singlemethodtypename:"EmbeddedSmoke.Motion, $assembly" \
    --singlemethodname:Advance --codegenopt:ObjectWriter=native -o:"$work/motion.o"
methods=0
while IFS= read -r file; do
    if [[ "$file" == *.data.* ]]; then continue; fi
    methods=1
    llvm-readobj --relocations "$file" > "$work/relocs"
    grep -qw RhpTrapThreads "$work/relocs"
    grep -qw RhpGcPoll "$work/relocs"
    if [[ $os == nds ]]; then
        # The hot function uses ARM even when the module defaults to Thumb.
        grep -qw R_ARM_CALL "$work/relocs"
    fi
    llvm-objdump -dr "$file" > "$work/asm"
    if grep -Ew '__atomic_load_4|dmb|mcr|isync|sync' "$work/asm"; then
        echo "Unexpected atomic helper or barrier in the GC probe for $os" >&2
        exit 1
    fi
done < "$work/motion.results.txt"
(( methods ))

# The lighter trap probe must not change the ordering of managed volatile reads.
case "$os" in
    nds) acquire=__atomic_load_4 ;;
    horizon) acquire=mcr ;;
    vita) acquire=dmb ;;
    psp) acquire=sync ;;
    *) acquire=isync ;;
esac
"${compiler[@]}" "${flags[@]}" --Os --singlemethodtypename:"EmbeddedSmoke.Motion, $assembly" \
    --singlemethodname:ReadPublished --codegenopt:ObjectWriter=native -o:"$work/published.o"
methods=0
while IFS= read -r file; do
    if [[ "$file" == *.data.* ]]; then continue; fi
    methods=1
    llvm-objdump -dr "$file" > "$work/asm"
    grep -qw "$acquire" "$work/asm"
done < "$work/published.results.txt"
(( methods ))
