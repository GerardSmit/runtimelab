#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Installs what publishes and runs a PSP app on an Ubuntu runner: pspdev's build for Ubuntu, clang and the LLVM headers,
# and the virtual X server of the emulator. The CI jobs that need the compiler (ILC), which does not run in the Alpine
# container of pspdev, use this. PSPDEV and LLVM_BIN go to the environment of the job's later steps.
#
# LLVM_VERSION is the LLVM version of the clang to install (22 by default).
set -euo pipefail

version=v20261203
sha256=31a0ce300f9d8551fb0687a6272459216015dbdfabc2ecbfddb1ac4ce1e7d6b0
llvm="${LLVM_VERSION:-22}"
directory="${RUNNER_TEMP:?}"

curl -fsSL --retry 3 -o "$directory/pspdev.tar.gz" \
    "https://github.com/pspdev/pspdev/releases/download/$version/pspdev-ubuntu-latest-x86_64.tar.gz"
echo "$sha256  $directory/pspdev.tar.gz" | sha256sum -c -
tar -xzf "$directory/pspdev.tar.gz" -C "$directory"

wget -qO "$directory/llvm.sh" https://apt.llvm.org/llvm.sh
sudo bash "$directory/llvm.sh" "$llvm"
sudo apt-get install -y --no-install-recommends "llvm-$llvm-dev" xvfb xauth

{
    echo "PSPDEV=$directory/pspdev"
    echo "LLVM_BIN=/usr/lib/llvm-$llvm/bin"
} >> "${GITHUB_ENV:?}"
