#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Sets up an Ubuntu runner to publish and run a 3DS app: devkitPro from the container of the platform, and the packages
# of the emulator, which needs a newer C library than that container has. DEVKITPRO and DEVKITARM go to the environment
# of the job's later steps.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd -P)"
source <(grep '^EMBEDDED_CI_IMAGE=' "$here/env.sh")
container="$(docker create "$EMBEDDED_CI_IMAGE")"
sudo docker cp "$container:/opt/devkitpro" /opt/
docker rm "$container" > /dev/null

source "$here/../emulator/horizon.sh"
sudo apt-get update
sudo apt-get install -y --no-install-recommends "${emulator_packages[@]}"

{
    echo "DEVKITPRO=/opt/devkitpro"
    echo "DEVKITARM=/opt/devkitpro/devkitARM"
} >> "${GITHUB_ENV:?}"
