#!/usr/bin/env bash
# Builds the sysroot of linux-armv6 in "$1" from Raspberry Pi OS (Raspbian) "bookworm", whose C library, startup files
# and libgcc are ARMv6. Runs on Ubuntu as a user that can use sudo. QEMU runs the apps with the same directory.
#
# upstream's eng/common/cross/build-rootfs.sh has no ARMv6 target.
set -euo pipefail

rootfs="$(realpath -m "$1")"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
sudo=$(command -v sudo || true)
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

$sudo apt-get update -q
$sudo env DEBIAN_FRONTEND=noninteractive apt-get install -y -q gpg gpgv python3-aiohttp python3-zstandard

# The fingerprint of the signing key of Raspbian, as www.raspbian.org publishes it.
key_fingerprint=A0DA38D0D76E8B5D638872819165938D90FDDD2E
curl -fsSL https://archive.raspbian.org/raspbian.public.key -o "$work/raspbian.key"
if [ "$(gpg --show-keys --with-colons "$work/raspbian.key" | grep -m1 '^fpr:' | cut -d: -f10)" != "$key_fingerprint" ]; then
  echo "Unexpected Raspbian signing key" >&2
  exit 1
fi
gpg --dearmor < "$work/raspbian.key" > "$work/raspbian.gpg"

rm -rf "$rootfs"
# The packages that "build-rootfs.sh" installs for a Debian target, without those that only CoreCLR needs.
/usr/bin/python3 -I "$script_dir/../../common/cross/install-debs.py" --force-check-gpg --keyring "$work/raspbian.gpg" \
  --arch armhf --mirror http://archive.raspbian.org/raspbian --rootfsdir "$rootfs" --suite bookworm \
  build-essential libicu-dev liblttng-ust-dev libunwind8-dev libkrb5-dev libssl-dev zlib1g-dev libbrotli-dev

# The directories in the root are links to those in "usr", which the packages expect and do not make themselves.
for directory in lib bin sbin; do
  if [ -d "$rootfs/$directory" ] && [ ! -L "$rootfs/$directory" ]; then
    cp -a "$rootfs/$directory/." "$rootfs/usr/$directory/"
    rm -rf "${rootfs:?}/$directory"
  fi
  ln -sfn "usr/$directory" "$rootfs/$directory"
done

# Absolute links point into the machine that built the sysroot, so make them relative.
find "$rootfs" -type l -lname '/*' | while read -r link; do
  target="$(readlink "$link")"
  case "$target" in
    "$rootfs"/*) ;;
    *) target="$rootfs$target" ;;
  esac
  ln -sfn "$(realpath -m -s --relative-to="$(dirname "$link")" "$target")" "$link"
done
