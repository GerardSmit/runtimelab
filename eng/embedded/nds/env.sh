# Environment of the Nintendo DS and DS Lite (ARM9) SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.

# The container that the build-only CI job builds the runtime in.
EMBEDDED_CI_IMAGE=devkitpro/devkitarm:latest

if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
export DEVKITPRO DEVKITARM="${DEVKITARM:-$DEVKITPRO/devkitARM}"

# The runtime and the managed libraries are built for 32-bit ARM, like linux-arm.
EMBEDDED_ARCH=arm
MANAGED_ARCH=arm
MANAGED_RID=linux-arm
