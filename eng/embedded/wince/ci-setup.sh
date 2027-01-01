#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Sets up an Ubuntu container for Windows CE, for the jobs of .github/workflows/nativeaot-llvm-embedded.yml: clang and
# lld, and newlib and the helpers of GCC for ARM. LLVM_BIN goes to the environment of the later steps.
#
# LLVM_VERSION is the LLVM version of the clang to install (22 by default).
set -euo pipefail

llvm="${LLVM_VERSION:-22}"
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y --no-install-recommends binutils-arm-none-eabi ca-certificates cmake curl gcc-arm-none-eabi git \
  gnupg libnewlib-arm-none-eabi libnewlib-dev libstdc++-arm-none-eabi-newlib lsb-release ninja-build python3 \
  software-properties-common wget
wget -qO /tmp/llvm.sh https://apt.llvm.org/llvm.sh
bash /tmp/llvm.sh "$llvm"
if [[ -n "${GITHUB_ENV:-}" ]]; then
  echo "LLVM_BIN=/usr/lib/llvm-$llvm/bin" >> "$GITHUB_ENV"
fi
