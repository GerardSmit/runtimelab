#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Publishes package smoke tests for a console and runs each in the console's emulator with run.sh.
#
# The tests are those of eng/embedded/package-smoke/publish.sh, which publishes them with the MSBuild SDK, and <packages>
# is its directory of packages. Without test names, the script runs the ones that emulator_tests in
# eng/embedded/emulator/<os>.sh lists, and publishes each with the settings that emulator_link gives it there. The
# toolchain of the console has to be installed. The programs are in artifacts/emulator-tests/<os>/<test>.
#
# Usage: test-smoke.sh <os> <packages> [test ...]
set -euo pipefail

os="${1:?expected the console, e.g. nds}"
packages="${2:?expected the directory with the packages}"
shift 2
rid="$os"
if [[ $rid == horizon ]]; then rid=3ds; fi
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
smoke="$repo/eng/embedded/package-smoke"
# shellcheck source=/dev/null
source "$repo/eng/embedded/emulator/$os.sh"
tests=("$@")
if [[ ${#tests[@]} == 0 ]]; then
    tests=("${emulator_tests[@]}")
fi

failed=()
for test in "${tests[@]}"; do
    out="$repo/artifacts/emulator-tests/$os/$test"
    rm -rf "$out"
    echo "::group::Publish $test for $os"
    link_settings=()
    if declare -p emulator_link > /dev/null 2>&1 && [[ -n "${emulator_link[$test]:-}" ]]; then
        read -r -a link_settings <<< "${emulator_link[$test]}"
    fi
    env OUT="$out" "${link_settings[@]}" bash "$smoke/publish.sh" "$rid" "$packages" "$test"
    echo "::endgroup::"
    if ! bash "$repo/eng/embedded/emulator/run.sh" "$os" "$out/$emulator_program"; then
        failed+=("$test")
    fi
done

if [[ ${#failed[@]} != 0 ]]; then
    echo "FAIL ${failed[*]} in the $os emulator" >&2
    exit 1
fi
echo "PASS ${tests[*]} in the $os emulator"
