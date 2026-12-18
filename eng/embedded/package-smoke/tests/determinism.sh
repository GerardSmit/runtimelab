#!/usr/bin/env bash
# Stage both real ILC output sets for the original multi-file comparison.
set -euo pipefail
out=${OUT:?set OUT to the parallel build directory}
app=${1:?path to Determinism.dll}
shift
testdir=$(cd "$(dirname "$0")" && pwd -P)
export SMOKE_EXE=ON
if [[ $# -eq 0 ]]; then
    sdk=${SDK:-$(cd "$testdir/../../../.." && pwd -P)/artifacts/bin/coreclr/horizon.arm.Release/aotsdk}
    set -- "-r:$sdk/llvm/*.dll" "-r:$sdk/framework/*.dll"
fi
OUT="$out" bash "$testdir/../compile.sh" horizon "$app" "$@"
OUT="$out/single" bash "$testdir/../compile.sh" horizon "$app" "$@" --parallelism:1

# Keep stale files out of the comparison without modifying any emulator data.
stage=$(mktemp -d "$out/sdmc.XXXXXXXX")
for folder in baseline compare; do
    sourceDir=$out
    if [[ $folder == compare ]]; then sourceDir="$out/single"; fi
    mkdir "$stage/$folder"
    while IFS= read -r file; do
        cp "$sourceDir/${file##*/}" "$stage/$folder/"
    done < "$sourceDir/app.results.txt"
done
printf 'Copy the contents of %s to a fresh emulator SD card.\n' "$stage"
