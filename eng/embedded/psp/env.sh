# Environment of the PSP SDK build. Sourced by eng/embedded/build-embedded-sdk.sh.
# See docs/workflow/building/coreclr/nativeaot-llvm-psp.md.

# The container that the build-only CI job builds the runtime in.
EMBEDDED_CI_IMAGE=pspdev/pspdev:latest

if [[ -z "${PSPDEV:-}" ]]; then
  echo "error: set PSPDEV to the pspdev installation." >&2
  exit 1
fi
if [[ -z "${PSP_O32:-}" ]]; then
  echo "error: set PSP_O32 to the o32 sysroot that eng/embedded/psp/build-o32-sysroot.sh builds." >&2
  exit 1
fi
export PSPDEV PSP_O32

# The PSP runs the ARM runtime on MIPS: the runtime and the managed libraries are built for 32-bit ARM, like
# linux-arm, whose layouts the o32 ABI shares.
EMBEDDED_ARCH=arm
MANAGED_ARCH=arm
MANAGED_RID=linux-arm

# The pass plugin that the sysroot's compiler wrappers load (see ExpandI64Shifts.cpp) goes into the SDK too, for the
# managed code.
embedded_post_install()
{
  cp "$PSP_O32"/lib/ExpandI64Shifts.* "$1/"
  # The libraries of the sysroot, for apps of the MSBuild SDK. A sysroot of an older script has none to pass on.
  rm -rf "$1/o32"
  if [[ -d "$PSP_O32/dist" ]]; then
    cp -R "$PSP_O32/dist" "$1/o32"
  fi
}
