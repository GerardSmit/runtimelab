# Environment of the PS Vita SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.

# The container that the build-only CI job builds the runtime in.
EMBEDDED_CI_IMAGE=vitasdk/vitasdk:latest

if [[ -z "${VITASDK:-}" ]]; then
  echo "error: set VITASDK to the VitaSDK installation." >&2
  exit 1
fi
export VITASDK

# The runtime and the managed libraries are built for 32-bit ARM, like linux-arm.
EMBEDDED_ARCH=arm
MANAGED_ARCH=arm
MANAGED_RID=linux-arm
