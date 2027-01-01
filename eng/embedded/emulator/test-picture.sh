#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Runs samples/ConsoleGame in an emulator and checks what it draws: check-picture.py has to find the background, the
# paddle and the ball in a picture of the screen, and the ball at another place in a later one.
#
# The emulator draws to a virtual X server that keeps its screen in a file, so the game itself needs no code for the test.
# The pictures are written to <directory> as first.png and second.png.
#
# Usage: test-picture.sh <os> <program file> <directory>
set -euo pipefail

os="${1:?expected the console, e.g. nds}"
program="$(cd "$(dirname "${2:?expected the program file}")" && pwd -P)/$(basename "$2")"
mkdir -p "${3:?expected a directory for the pictures}"
pictures="$(cd "$3" && pwd -P)"
repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
timeout="${EMULATOR_TIMEOUT:-120}"
emulator_dir="${EMULATOR_DIR:-$repo/artifacts/emulator}"
# shellcheck source=/dev/null
source "$repo/eng/embedded/emulator/$os.sh"
mkdir -p "$emulator_dir"
emulator_dir="$(cd "$emulator_dir" && pwd -P)"
emulator_install

work="$(mktemp -d)"
mkdir "$work/config" "$work/screen"
export EMULATOR_SCREEN_DIR="$work/screen"
set -m
emulator_run "$program" "$work/config" > "$work/output.log" 2>&1 < /dev/null &
emulator=$!
set +m
stop()
{
    kill -TERM -- "-$emulator" 2> /dev/null || true
    sleep 1
    kill -KILL -- "-$emulator" 2> /dev/null || true
    wait "$emulator" 2> /dev/null || true
    rm -rf "$work"
}
trap stop EXIT

check()
{
    python3 "$repo/eng/embedded/emulator/check-picture.py" "$work/screen/Xvfb_screen0" "$@"
}

start=$SECONDS
until check "$pictures/first.png" > "$work/check.log" 2>&1; do
    if (( SECONDS - start >= timeout )) || ! kill -0 "$emulator" 2> /dev/null; then
        cat "$work/check.log"
        cat -v "$work/output.log"
        echo "FAIL $(basename "$program"): the game did not appear within $((SECONDS - start)) s" >&2
        exit 1
    fi
    sleep 1
done
cat "$work/check.log"
place="$(tail -n 1 "$work/check.log")"
# Nobody moves the paddle, so the ball leaves the screen at the bottom in each round. A picture of that moment has only a
# part of the ball: take another one.
for attempt in {1..10}; do
    sleep 1
    if check "$pictures/second.png" "$place" > "$work/check.log" 2>&1; then
        break
    fi
    if (( attempt == 10 )) || ! kill -0 "$emulator" 2> /dev/null; then
        cat "$work/check.log"
        echo "FAIL $(basename "$program"): no later picture is right" >&2
        exit 1
    fi
done
cat "$work/check.log"
echo "PASS $(basename "$program"): the game draws and the ball moves"
