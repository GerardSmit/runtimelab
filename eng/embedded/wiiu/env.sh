# Environment of the Wii U SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.
# See docs/workflow/building/coreclr/nativeaot-llvm-wiiu.md.

# The container that the build-only CI job builds the runtime in.
EMBEDDED_CI_IMAGE=devkitpro/devkitppc:latest

if [[ -z "${DEVKITPRO:-}" ]]; then
  echo "error: set DEVKITPRO to the devkitPro installation." >&2
  exit 1
fi
export DEVKITPRO DEVKITPPC="${DEVKITPPC:-$DEVKITPRO/devkitPPC}"

EMBEDDED_BYTE_ORDER=big
