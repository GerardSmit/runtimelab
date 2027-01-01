#!/usr/bin/env bash
# Stage both real ILC output sets for the original multi-file comparison: the test is published twice, once with
# default parallelism and once with a single compiler thread.
#
# Usage: determinism.sh <runtime identifier> <packages> [arguments]
set -euo pipefail
rid=${1:?expected the runtime identifier of a console, e.g. 3ds}
packages=${2:?expected the directory with the packages}
shift 2
testdir=$(cd "$(dirname "$0")" && pwd -P)
repo=$(cd "$testdir/../../../.." && pwd -P)
export OUT=${OUT:-$repo/artifacts/package-smoke/$rid/Determinism}
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd -P)
stage=$(mktemp -d "$OUT/sdmc.XXXXXXXX")

# Keep stale files out of the comparison without modifying any emulator data.
copy_objects()
{
    mkdir "$stage/$1"
    local file
    while IFS= read -r file; do
        cp "$file" "$stage/$1/"
    done < "$OUT/native/app.results.txt"
}

bash "$testdir/../publish.sh" "$rid" "$packages" Determinism "$@"
copy_objects baseline
SMOKE_PARALLELISM=1 bash "$testdir/../publish.sh" "$rid" "$packages" Determinism "$@"
copy_objects compare
printf 'Copy the contents of %s to a fresh emulator SD card.\n' "$stage"
