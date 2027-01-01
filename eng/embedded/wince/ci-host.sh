#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Sets up an Ubuntu runner to publish and run a Windows CE app: what ci-setup.sh installs, and the packages that building
# the emulator needs. LLVM_BIN goes to the environment of the job's later steps.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd -P)"
sudo --preserve-env=GITHUB_ENV,LLVM_VERSION "$here/ci-setup.sh"

source "$here/../emulator/wince.sh"
sudo apt-get install -y --no-install-recommends "${emulator_packages[@]}"
