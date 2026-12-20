#!/usr/bin/env bash
# Build the small 3DS benchmarks separately to isolate their dependency graphs.
set -euo pipefail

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
export FOOTPRINT=ON MEASURE=${MEASURE:-OFF}
unset SMOKE_EXE GAME_LOOP

for name in EMPTY HELLO CALCULATOR COLLECTIONS EXCEPTIONS GRAPHICS ALLOCATION; do
    out="$root/$profile/$name"
    if [[ $MEASURE == ON ]]; then out="$out/measured"; fi
    dotnet build "$here/Footprint.csproj" -c Release --artifacts-path "$out/managed" \
        -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false \
        -p:Workload="$name" -p:Measure="$([[ $MEASURE == ON ]] && echo true || echo false)" \
        -p:NativeAotEmbeddedProfile="$profile"
    export OUT="$out"
    bash "$smoke/compile.sh" horizon "$out/managed/bin/Footprint/release/Footprint.dll" "$@"
    bash "$smoke/link.sh" horizon
    python3 "$here/report.py" "$out"
done
