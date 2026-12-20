#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Runs a console program in an emulator and checks its exit code.
#
# The program writes its output to a channel that the emulator passes to the host, and ends it with the line
# "PackageSmoke exit <code>" (eng/embedded/package-smoke/host.c does). The run passes when the code is the expected
# one, and fails on another code, when the emulator stops without the line, or after a timeout, because a program
# that hangs or crashes on a console usually keeps the emulator running.
#
# Each console has a file eng/embedded/emulator/<os>.sh that defines two functions:
#   emulator_install         installs the emulator into $emulator_dir, if it is not there already
#   emulator_run <rom> <dir> runs the program file <rom> with a configuration in the empty directory <dir>, and prints
#                            the program's output on the standard output
# and can set emulator_stopped to an extended regular expression for the output of an emulator that keeps running after
# the console stopped (powered off or crashed).
#
# EMULATOR_DIR says where the emulators are installed (artifacts/emulator by default); CI caches it.
# EMULATOR_TIMEOUT is the timeout in seconds (300 by default).
#
# Usage: run.sh <os> <program file> [expected exit code, 100 by default]
set -euo pipefail

os="${1:?expected the console, e.g. nds}"
program="${2:?expected the program file}"
expected="${3:-100}"
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
timeout="${EMULATOR_TIMEOUT:-300}"
emulator_dir="${EMULATOR_DIR:-$repo/artifacts/emulator}"
if [[ ! -f "$repo/eng/embedded/emulator/$os.sh" ]]; then
    echo "error: there is no emulator for $os (eng/embedded/emulator/$os.sh)." >&2
    exit 2
fi
# shellcheck source=/dev/null
source "$repo/eng/embedded/emulator/$os.sh"
mkdir -p "$emulator_dir"
emulator_dir="$(cd "$emulator_dir" && pwd -P)"
emulator_install

program="$(cd "$(dirname "$program")" && pwd -P)/$(basename "$program")"
work="$(mktemp -d)"
log="$work/output.log"
mkdir "$work/config"

# Run the emulator in its own process group, so that stopping it also stops the processes it started.
set -m
emulator_run "$program" "$work/config" > "$log" 2>&1 < /dev/null &
emulator=$!
set +m
stop()
{
    kill -TERM -- "-$emulator" 2> /dev/null || true
    sleep 1
    kill -KILL -- "-$emulator" 2> /dev/null || true
    wait "$emulator" 2> /dev/null || true
}
trap 'stop; rm -rf "$work"' EXIT

start=$SECONDS
result=
status=timeout
while :; do
    result="$(grep -aoE 'PackageSmoke exit -?[0-9]+' "$log" | head -n 1 | sed 's/.* //' || true)"
    if [[ -n "$result" ]]; then
        status=exited
        break
    fi
    if ! kill -0 "$emulator" 2> /dev/null ||
        { [[ -n "${emulator_stopped:-}" ]] && grep -aqE "$emulator_stopped" "$log"; }; then
        status=stopped
        break
    fi
    if (( SECONDS - start >= timeout )); then
        break
    fi
    sleep 1
done
elapsed=$((SECONDS - start))
stop

echo "----- output of $(basename "$program") in the $os emulator -----"
cat -v "$log"
echo "-----"
case "$status" in
    exited)
        if [[ "$result" == "$expected" ]]; then
            echo "PASS $(basename "$program"): exit code $result in ${elapsed} s"
            exit 0
        fi
        echo "FAIL $(basename "$program"): exit code $result, expected $expected" >&2 ;;
    stopped) echo "FAIL $(basename "$program"): the console stopped after ${elapsed} s without an exit code" >&2 ;;
    timeout) echo "FAIL $(basename "$program"): no exit code after ${timeout} s" >&2 ;;
esac
exit 1
