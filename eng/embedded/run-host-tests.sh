#!/usr/bin/env bash
# Builds and runs the tests of the embedded platforms' OS layer that run on the build machine
# (src/tests/nativeaot/Embedded/HostTests), then the tests of the embedded platforms' SDK scripts.
# Needs cmake, ninja, a C/C++ compiler and python3.
#
# Usage: run-host-tests.sh [build directory]
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
build="${1:-$repo/artifacts/obj/embedded-host-tests}"

cmake -G Ninja -S "$repo/src/tests/nativeaot/Embedded/HostTests" -B "$build" -DCMAKE_BUILD_TYPE=Debug
cmake --build "$build"
ctest --test-dir "$build" --output-on-failure

for test in "$repo"/eng/embedded/*/test_*.py "$repo"/eng/embedded/*/test/test_*.py "$repo"/eng/embedded/*/overlays/test/test_*.py; do
  python3 -I "$test"
done
