#!/usr/bin/env bash
# Package ILC's native objects using the matching console SDK.
set -euo pipefail
os=${1:?console}
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
sdk=${SDK:-$repo/artifacts/bin/coreclr/$os.arm.Release/aotsdk}
out=${OUT:-$repo/artifacts/package-smoke/$os}
sdk=$(realpath "$sdk")
out=$(realpath "$out")
if [[ $os == nds ]]; then
    if [[ -n ${NDS_DRIVER:-} ]]; then NDS_DRIVER=$(realpath "$NDS_DRIVER"); fi
    if [[ -n ${NDS_NITROFS:-} ]]; then NDS_NITROFS=$(realpath "$NDS_NITROFS"); fi
fi
if [[ ${OVERLAY_MODE:-Static} != Static ]]; then
    # Code overlays (eng/embedded/overlays) need the console's backend.
    if [[ ! -f $repo/eng/embedded/$os/overlays/backend.py ]]; then
        echo "OVL100 $os has no code overlay backend" >&2
        exit 1
    fi
    if [[ -n ${OVERLAY_RULES:-} ]]; then OVERLAY_RULES=$(realpath "$OVERLAY_RULES"); fi
fi
host="$repo/eng/embedded/package-smoke/host.c"
objects=()
while IFS= read -r obj; do objects+=("$out/${obj##*/}"); done < "$out/app.results.txt"
cd "$out"
boot="$sdk/libbootstrapperdll.Llvm.o"
defines=("-DSMOKE_EXPECTED=${SMOKE_EXPECTED:-100}")
if [[ $os == wiiu && ${WIIU_HEADLESS:-OFF} == ON ]]; then
    defines+=(-DWIIU_HEADLESS)
fi
if [[ ${CONCURRENCY:-OFF} == ON ]]; then
    if [[ ${GAME_LOOP:-OFF} == ON || ${SMOKE_EXE:-OFF} == ON || ${FOOTPRINT:-OFF} == ON ]]; then
        echo "Concurrency requires its own library smoke host" >&2
        exit 1
    fi
    defines+=(-DCONCURRENCY)
fi
if [[ ${FOOTPRINT:-OFF} == ON ]]; then
    if [[ $os != horizon || ${GAME_LOOP:-OFF} == ON || ${SMOKE_EXE:-OFF} == ON ]]; then
        echo "Footprint requires a standalone horizon library" >&2
        exit 1
    fi
    defines+=(-DFOOTPRINT)
    if [[ ${MEASURE:-OFF} == ON ]]; then defines+=(-DFOOTPRINT_METRICS); fi
fi
if [[ ${GAME_LOOP:-OFF} == ON ]]; then
    case $os in
        nds|horizon) ;;
        *) echo "GameLoop supports nds and horizon" >&2; exit 1 ;;
    esac
    # The largest mode allocates 32,780 bytes per frame into a signed 32-bit counter.
    frames=${GAME_FRAMES:-1200}
    if [[ ! $frames =~ ^[1-9][0-9]{0,4}$ || $frames -gt 60000 ]]; then
        echo "GAME_FRAMES must be between 1 and 60000" >&2
        exit 1
    fi
    if [[ ${GAME_VRAM:-ON} == ON ]]; then defines+=(-DGAME_VRAM); fi
    defines+=(-DGAME_LOOP "-DGAME_STACK_KB=${GAME_STACK_KB:-64}" "-DGAME_FRAMES=$frames"
              "-DGAME_WINDOW_KB=${GAME_WINDOW_KB:-896}"
              "-DGAME_HEAP_KB=${GAME_HEAP_KB:-512}"
              "-DGAME_LINEAR_KB=${GAME_LINEAR_KB:-32}")
fi
if [[ ${SMOKE_EXE:-OFF} == ON ]]; then
    case $os in
        horizon|nds) copy="$DEVKITPRO/devkitARM/bin/arm-none-eabi-objcopy" ;;
        wii|gamecube|wiiu) copy="$DEVKITPRO/devkitPPC/bin/powerpc-eabi-objcopy" ;;
        psp) copy=psp-objcopy ;;
        vita) copy=arm-vita-eabi-objcopy ;;
    esac
    "$copy" --redefine-sym main=smoke_main "$sdk/libbootstrapper.Llvm.o" startup.o
    boot=startup.o
    defines+=(-DSMOKE_EXE)
    if [[ ${SMOKE_THREAD_STRESS:-OFF} == ON ]]; then defines+=(-DSMOKE_THREAD_STRESS); fi
fi
# Use the same SDK disassembler as the linker. Check every ILC partition
# (including discarded code), then the linked SDK, PAL and runtime code.
validate_instructions() {
    local options=()
    if [[ ${ISA_STRICT:-OFF} == ON ]]; then options+=(--strict); fi
    if [[ ${CEMU_26:-OFF} == ON ]]; then options+=(--cemu-2.6); fi
    python3 "$repo/eng/embedded/validate-instructions.py" "${options[@]}" \
        --json app.isa.json "$os" "${objects[@]}" app.elf
}

libs=("${objects[@]}" "$boot" -L"$sdk" -Wl,--gc-sections,-Map,app.map -Wl,--start-group
      -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm -lSystem.Native -laotminipal)
case $os in
    nds|horizon)
        export PATH="$DEVKITPRO/devkitARM/bin:$DEVKITPRO/tools/bin:$PATH"
        if [[ $os == nds ]]; then
            # A native driver can implement package_smoke_run for a library
            # with its own exported entry points. Keep it outside ILC planning.
            if [[ -n ${NDS_DRIVER:-} ]]; then libs+=("$NDS_DRIVER" -lfat); fi
            if [[ -n ${NDS_WINDOW_KB:-} ]]; then
                [[ $NDS_WINDOW_KB =~ ^[1-9][0-9]{0,3}$ ]] && (( NDS_WINDOW_KB % 4 == 0 )) ||
                    { echo "OVL110 NDS_WINDOW_KB must be a positive multiple of 4 below 10000" >&2; exit 1; }
                defines+=("-DNDS_WINDOW_KB=$NDS_WINDOW_KB")
            fi
            if [[ ${CONCURRENCY:-OFF} == ON ]]; then libs+=(-Wl,--wrap=RhpGcPoll); fi
            # Keep the ARM9 load image below 0x022c0000 for this package heap profile.
            sed 's/LENGTH = 0x27c000/LENGTH = 0x2bc000/' "$DEVKITPRO/calico/lib/ds9.ld" > ds9-smoke.ld
            flags=(-mcpu=arm946e-s -mfloat-abi=soft -marm -specs="$DEVKITPRO/calico/share/ds9.specs")
            rom=()
            # The code overlay cache (eng/embedded/overlays) with the DS backend: NitroFS
            # storage and the ARM9 Thumb gate in eng/embedded/nds/overlays.
            overlay="$repo/eng/embedded/overlays"
            backend="$repo/eng/embedded/nds/overlays"
            planner=(python3 "$overlay/planner.py" --target nds)
            mode=${OVERLAY_MODE:-Static}
            case "$mode" in
                Static) ;;
                Plan|Overlay)
                    if [[ ${CONCURRENCY:-OFF} == ON || ${SMOKE_THREAD_STRESS:-OFF} == ON ]]; then
                        echo "OVL150 overlays require a single execution context" >&2
                        exit 1
                    fi
                    plan=("${planner[@]}" plan --rules "${OVERLAY_RULES:?set OVERLAY_RULES}")
                    if [[ $mode == Plan ]]; then
                        "${plan[@]}" --out overlay-plan "${objects[@]}"
                        exit 0
                    fi
                    "${plan[@]}" --out banks --emit --script "$DEVKITPRO/calico/lib/ds9.ld" "${objects[@]}"
                    cp banks/bank.ld ds9-smoke.ld
                    for i in "${!objects[@]}"; do libs[i]="banks/${objects[i]##*/}"; done
                    trace=${OVERLAY_TRACE_ENTRIES:-0}
                    [[ $trace =~ ^(0|[1-9][0-9]{0,4})$ ]] || { echo "Invalid OVERLAY_TRACE_ENTRIES" >&2; exit 1; }
                    # Per-console cache settings (overlay-backend.h) can be overridden here.
                    settings=(-DOVERLAY_TRACE_ENTRIES="$trace")
                    for setting in OVERLAY_PREFETCH_BUDGET OVERLAY_LITERAL_PAGES OVERLAY_LITERAL_SLAB; do
                        if [[ -n ${!setting:-} ]]; then
                            [[ ${!setting} =~ ^[0-9]{1,9}$ ]] || { echo "Invalid $setting" >&2; exit 1; }
                            settings+=("-D$setting=${!setting}")
                        fi
                    done
                    overlay_includes=(-I"$DEVKITPRO/libnds/include" -I"$DEVKITPRO/calico/include" -Ibanks -I"$backend" -I"$overlay")
                    arm-none-eabi-gcc "${flags[@]}" -Os -DDS -D__NDS__ -DARM9 "${settings[@]}" "${overlay_includes[@]}" \
                        -c "$overlay/overlays.c" -o banks/overlays.o
                    arm-none-eabi-gcc "${flags[@]}" -Os -DDS -D__NDS__ -DARM9 "${overlay_includes[@]}" \
                        -c "$backend/storage.c" -o banks/storage.o
                    arm-none-eabi-gcc "${flags[@]}" -c "$backend/gate.S" -o banks/gate.o
                    arm-none-eabi-gcc "${flags[@]}" -c banks/entries.S -o banks/entries.o
                    libs=(banks/entries.o banks/gate.o banks/overlays.o banks/storage.o "${libs[@]}")
                    image=${NDS_ROM_FILENAME:-app.nds}
                    [[ $image =~ ^[[:alnum:]_-][[:alnum:]_.-]*\.[nN][dD][sS]$ && ${#image} -le 127 ]] ||
                        { echo "OVL190 expected a root .nds filename in NDS_ROM_FILENAME" >&2; exit 1; }
                    defines+=(-DOVERLAYS "-DNDS_ROM_PATH=\"fat:/$image\"")
                    if [[ -z ${NDS_DRIVER:-} ]]; then libs+=(-lfat); fi
                    rom=(-d banks/rom)
                    ;;
                *) echo "OVERLAY_MODE must be Static, Plan or Overlay" >&2; exit 1 ;;
            esac
            arm-none-eabi-gcc "${flags[@]}" -DDS -D__NDS__ -DARM9 -I"$DEVKITPRO/libnds/include" -I"$DEVKITPRO/calico/include" "${defines[@]}" -c "$host" -o host.o
            if ! arm-none-eabi-g++ "${flags[@]}" -T ds9-smoke.ld -Wl,--no-enum-size-warning -o app.elf host.o "${libs[@]}" -L"$DEVKITPRO/libnds/lib" -L"$DEVKITPRO/calico/lib" -lnds9 -lcalico_ds9 -lm -Wl,--end-group 2>nds-link.log; then
                cat nds-link.log >&2
                if grep -Eq 'region .lma9. overflowed' nds-link.log; then
                    echo "OVL100 ARM9 boot image exceeds linker capacity" >&2
                fi
                if grep -Eq 'region .main. overflowed' nds-link.log; then
                    echo "OVL110 ARM9 resident allocations exceed main RAM" >&2
                fi
                exit 1
            fi
            cat nds-link.log >&2
            if [[ $mode == Overlay ]]; then
                "${planner[@]}" pack --out banks app.elf
            fi
            "${planner[@]}" budget --reserve "${NDS_RUNTIME_RESERVE:-16384}" app.elf
            python3 "${host%/*}/specialize-arm-unwind.py" "$os" app.elf
            validate_instructions
            stage=$(mktemp -d .nds-publish.XXXXXX)
            trap 'rm -rf -- "${stage:?}"' EXIT
            if [[ -n ${NDS_NITROFS:-} ]]; then
                [[ -d $NDS_NITROFS && ! -e $NDS_NITROFS/banks.bin && ! -L $NDS_NITROFS/banks.bin ]] || { echo "OVL140 invalid asset directory or reserved banks.bin" >&2; exit 1; }
                if [[ $mode == Overlay ]]; then
                    mkdir "$stage/rom"
                    cp -R -- "$NDS_NITROFS/." "$stage/rom/"
                    cp -- banks/rom/banks.bin "$stage/rom/"
                    rom=(-d "$stage/rom")
                else
                    rom=(-d "$NDS_NITROFS")
                fi
            fi
            verify=(--static)
            if [[ $mode == Overlay ]]; then verify=(--out banks); fi
            "${NDSTOOL:-ndstool}" -c "$stage/app.nds" -9 app.elf -7 "$DEVKITPRO/calico/bin/ds7_maine.elf" "${rom[@]}"
            "${planner[@]}" verify-rom --elf app.elf "${verify[@]}" "$stage/app.nds"
            mv -f -- "$stage/app.nds" app.nds
        else
            if [[ ${FOOTPRINT:-OFF} == ON && ${MEASURE:-OFF} == ON ]]; then
                libs+=(-Wl,--wrap=RhpGcPoll)
            fi
            flags=(-specs=3dsx.specs -march=armv6k -mtune=mpcore -mfloat-abi=hard -mtp=soft)
            arm-none-eabi-gcc "${flags[@]}" -DCTR -D__3DS__ -I"$DEVKITPRO/libctru/include" "${defines[@]}" -c "$host" -o host.o
            if [[ ${SMOKE_EXE:-OFF} == ON ]]; then
                # pal_config normally comes from the Unix build. Use the newlib defaults.
                mkdir -p include
                : > include/pal_config.h
                arm-none-eabi-gcc "${flags[@]}" -Os -ffunction-sections -D__3DS__ -DHOST_UNIX -DNDEBUG \
                    -I"$DEVKITPRO/libctru/include" -Iinclude -I"$repo/src/native" -I"$repo/src/native/inc" \
                    -I"$repo/src/native/libs/Common" -I"$repo/src/native/libs/System.Native" \
                    -c "${host%/*}/tests/horizon.c" -o horizon.o
                libs=(horizon.o "${libs[@]}")
            fi
            arm-none-eabi-g++ "${flags[@]}" -Wl,--no-enum-size-warning -o app.elf host.o "${libs[@]}" -L"$DEVKITPRO/libctru/lib" -lctru -lm -Wl,--end-group
            python3 "${host%/*}/specialize-arm-unwind.py" "$os" app.elf
            validate_instructions
            3dsxtool app.elf app.3dsx
        fi ;;
    wii|gamecube|wiiu)
        export PATH="$DEVKITPRO/devkitPPC/bin:$DEVKITPRO/tools/bin:$PATH"
        flags=(-mcpu=750 -meabi -mhard-float)
        case $os in
            wii) flags+=(-mrvl -DOGC -DHW_RVL); dir=wii ;;
            gamecube) flags+=(-mogc -DOGC -DHW_DOL); dir=cube ;;
            wiiu) flags+=(-specs="$DEVKITPRO/wut/share/wut.specs" -DWUT);;
        esac
        powerpc-eabi-gcc "${flags[@]}" -I"$DEVKITPRO/libogc/include" -I"$DEVKITPRO/wut/include" "${defines[@]}" -c "$host" -o host.o
        if [[ $os == wiiu ]]; then
            powerpc-eabi-gcc "${flags[@]}" -o app.elf host.o "${libs[@]}" -lstdc++compat -L"$DEVKITPRO/wut/lib" -lwut -lm -Wl,--end-group
            validate_instructions
            powerpc-eabi-objcopy -R .note.GNU-stack app.elf clean.elf
            elf2rpl clean.elf app.rpx
        else
            powerpc-eabi-gcc "${flags[@]}" -o app.elf host.o "${libs[@]}" -lstdc++compat -L"$DEVKITPRO/libogc/lib/$dir" -logc -lm -Wl,--end-group
            validate_instructions
            elf2dol app.elf app.dol
        fi ;;
    psp)
        "$PSP_O32/bin/psp-o32-clang" -DSONY_PSP -I"$PSP_O32/psp/sdk/include" "${defines[@]}" -c "$host" -o host.o
        "$PSP_O32/bin/psp-o32-link" -specs="$PSP_O32/psp/lib/o32-prx.specs" -Wl,-q,-T"$PSP_O32/psp/sdk/lib/linkfile.prx" \
            -Wl,-zmax-page-size=128 -o app.elf host.o "${libs[@]}" "$PSP_O32/psp/sdk/lib/prxexports.o" -lm -Wl,--end-group
        psp-fixup-imports app.elf
        validate_instructions
        "$PSP_O32/bin/psp-prxgen" app.elf app.prx
        mksfoex -d MEMSIZE=1 "PackageSmoke" PARAM.SFO
        pack-pbp EBOOT.PBP PARAM.SFO NULL NULL NULL NULL NULL app.prx NULL ;;
    vita)
        flags=(-mthumb -mcpu=cortex-a9 -mfpu=neon -mfloat-abi=hard -pthread)
        arm-vita-eabi-gcc "${flags[@]}" -DSONY_VITA "${defines[@]}" -c "$host" -o host.o
        arm-vita-eabi-g++ "${flags[@]}" -Wl,-q,--no-enum-size-warning -o app.elf host.o "${libs[@]}" -lm -Wl,--end-group
        validate_instructions
        vita-elf-create app.elf app.velf
        vita-make-fself -c app.velf eboot.bin
        vita-mksfoex -s TITLE_ID=NAOT00001 "PackageSmoke" param.sfo
        vita-pack-vpk -s param.sfo -b eboot.bin app.vpk ;;
    *) exit 2 ;;
esac
