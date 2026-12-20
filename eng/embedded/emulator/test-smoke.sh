#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Builds package smoke tests for a console and runs each in the console's emulator with run.sh.
#
# The tests are the projects of eng/embedded/package-smoke: PackageSmoke, or tests/<name>/<name>.csproj. Without test
# names, the script runs the ones that emulator_tests in eng/embedded/emulator/<os>.sh lists, and links each with the
# variables that emulator_link gives it there. ILC and SDK are those of
# eng/embedded/package-smoke/compile.sh, and the console's SDK has to be set up for link.sh. DOTNET is the .NET 11 SDK
# that builds the test projects, the repository's dotnet.sh by default. The programs are in
# artifacts/emulator-tests/<os>/<test>.
#
# Usage: test-smoke.sh <os> [test ...]
set -euo pipefail

os="${1:?expected the console, e.g. nds}"
shift
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
smoke="$repo/eng/embedded/package-smoke"
# shellcheck source=/dev/null
source "$repo/eng/embedded/emulator/$os.sh"
tests=("$@")
if [[ ${#tests[@]} == 0 ]]; then
    tests=("${emulator_tests[@]}")
fi
read -r -a dotnet <<< "${DOTNET:-$repo/dotnet.sh}"

failed=()
for test in "${tests[@]}"; do
    project="$smoke/tests/$test/$test.csproj"
    if [[ "$test" == PackageSmoke ]]; then
        project="$smoke/PackageSmoke.csproj"
    fi
    out="$repo/artifacts/emulator-tests/$os/$test"
    rm -rf "$out"
    mkdir -p "$out"
    echo "::group::Build $test for $os"
    "${dotnet[@]}" build "$project" -c Release -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false \
        --artifacts-path "$repo/artifacts/package-smoke"
    OUT="$out" bash "$smoke/compile.sh" "$os" "$repo/artifacts/package-smoke/bin/$test/release/$test.dll"
    link_settings=()
    if declare -p emulator_link > /dev/null 2>&1 && [[ -n "${emulator_link[$test]:-}" ]]; then
        read -r -a link_settings <<< "${emulator_link[$test]}"
    fi
    env OUT="$out" "${link_settings[@]}" bash "$smoke/link.sh" "$os"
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
