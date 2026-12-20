# Environment of the Wii and GameCube SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.
# See docs/workflow/building/coreclr/nativeaot-llvm-wii.md.

# The container that the build-only CI job builds the runtime in.
EMBEDDED_CI_IMAGE=devkitpro/devkitppc:latest

if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
export DEVKITPRO DEVKITPPC="${DEVKITPPC:-$DEVKITPRO/devkitPPC}"

# The Wii runs the ARM runtime on a big-endian PowerPC: ILC compiles the managed code for armeb, which has the
# layouts of linux-arm with big-endian data and that the PowerPC EABI shares. The runtime is built with the ARM
# definitions, and the managed libraries are the linux-arm ones built big-endian (IsBigEndian).
EMBEDDED_ARCH=arm
MANAGED_ARCH=arm
MANAGED_RID=linux-arm
EMBEDDED_BYTE_ORDER=big
