# Environment of the Windows CE (Pocket PC and Windows Mobile) SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.

# The container that the CI job builds the runtime in.
EMBEDDED_CI_IMAGE=ubuntu:24.04

# The runtime and the managed libraries are built for 32-bit ARM, like linux-arm.
EMBEDDED_ARCH=arm
MANAGED_ARCH=arm
MANAGED_RID=linux-arm

# It has sockets and a secure random source.
EMBEDDED_TLS=true

# The toolchain file links the configuration checks with the platform library.
if [[ "$mode" != --managed-only ]]; then
  export WINCE_SDK="$repo/artifacts/obj/wince-sdk"
  "$platforms/wince/build-sdk.sh" "$WINCE_SDK"
fi

embedded_post_install()
{
  mkdir -p "$1/wince"
  cp -R "$WINCE_SDK"/* "$1/wince/"
}
