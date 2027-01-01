#!/usr/bin/env bash
# Build the small 3DS benchmarks separately to isolate their dependency graphs.
#
# Usage: build.sh <packages> [arguments]
set -euo pipefail
packages=${1:?expected the directory with the packages}
shift

here=$(cd "$(dirname "$0")" && pwd -P)
smoke=$(cd "$here/../.." && pwd -P)
root=${OUT:-"$PWD/artifacts/footprint"}
mkdir -p "$root"
root=$(cd "$root" && pwd -P)
profile=${NativeAotEmbeddedProfile:-Full}
case "$profile" in
    Full|Compact|Minimal) ;;
    *) echo "Invalid profile: $profile" >&2; exit 1 ;;
esac
export FOOTPRINT=ON MEASURE=${MEASURE:-OFF} NativeAotEmbeddedProfile="$profile"
unset SMOKE_EXE GAME_LOOP

for name in EMPTY HELLO CALCULATOR COLLECTIONS EXCEPTIONS GRAPHICS ALLOCATION; do
    out="$root/$profile/$name"
    if [[ $MEASURE == ON ]]; then out="$out/measured"; fi
    OUT="$out" bash "$smoke/publish.sh" 3ds "$packages" Footprint \
        -p:Workload="$name" -p:Measure="$([[ $MEASURE == ON ]] && echo true || echo false)" "$@"
    python3 "$here/report.py" "$out/native"
done
