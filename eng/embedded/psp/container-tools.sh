#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Makes the toolchain of the PSP usable on a Linux machine that has Docker but not pspdev: starts the pspdev container with
# the o32 sysroot, and writes scripts with the names of the tools, which run them there. CI needs this to publish an app for
# the PSP: the compiler (ILC) runs on glibc, and the container of pspdev is Alpine, which has musl.
#
# The sysroot goes to <directory>/sysroot and is only built if it is not there yet. The script prints the lines
# "PSPDEV=..." and "PSP_O32=..." for the environment. The container sees the repository at the same path as the machine, so
# <directory> has to be in the repository.
#
# Usage: container-tools.sh <directory>
set -euo pipefail

repo="$(cd "$(dirname "$0")/../../.." && pwd -P)"
mkdir -p "${1:?expected a directory in the repository}"
directory="$(cd "$1" && pwd -P)"
source <(grep '^EMBEDDED_CI_IMAGE=' "$repo/eng/embedded/psp/env.sh")
container=nativeaot-llvm-psp

docker rm -f "$container" > /dev/null 2>&1 || true
docker run -d --name "$container" -v "$repo:$repo" -w "$repo" "$EMBEDDED_CI_IMAGE" sleep infinity > /dev/null
docker exec -e EMBEDDED_CI_DIR="$directory/sysroot" "$container" eng/embedded/psp/ci-setup.sh >&2

# write_tools <directory in the container> <directory of the scripts>
write_tools()
{
    mkdir -p "$2"
    local tool
    for tool in $(docker exec "$container" ls "$1"); do
        printf '#!/bin/sh\nexec docker exec -i -w "$PWD" %s "%s/%s" "$@"\n' "$container" "$1" "$tool" > "$2/$tool"
        chmod +x "$2/$tool"
    done
}

rm -rf "$directory/tools"
write_tools /usr/local/pspdev/bin "$directory/tools/pspdev/bin"
write_tools "$directory/sysroot/psp-o32/bin" "$directory/tools/psp-o32/bin"
ln -s "$directory/sysroot/psp-o32/psp" "$directory/tools/psp-o32/psp"
echo "PSPDEV=$directory/tools/pspdev"
echo "PSP_O32=$directory/tools/psp-o32"
