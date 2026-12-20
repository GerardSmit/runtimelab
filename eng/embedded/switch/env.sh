# Environment of the Nintendo Switch SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.
# See docs/workflow/building/coreclr/nativeaot-llvm-switch.md.

if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
export DEVKITPRO DEVKITA64="${DEVKITA64:-$DEVKITPRO/devkitA64}"

# The runtime and the managed libraries are built for 64-bit ARM, like linux-arm64.
EMBEDDED_ARCH=arm64
MANAGED_ARCH=arm64
MANAGED_RID=linux-arm64
