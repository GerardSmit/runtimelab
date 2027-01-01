#!/usr/bin/env bash
# Builds the sysroot of a 32-bit ARM target in "$2" and runs on Ubuntu as a user that can use sudo. QEMU runs the apps
# with the same directory. "$1" is the target:
#   armv6  Raspberry Pi OS (Raspbian) "bookworm", whose C library, startup files and libgcc are ARMv6. upstream's
#          eng/common/cross/build-rootfs.sh has no ARMv6 target.
#   arm    Debian "bookworm" armhf, which is ARMv7.
set -euo pipefail

arch="$1"
rootfs="$(realpath -m "$2")"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
sudo=$(command -v sudo || true)
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

$sudo apt-get update -q
$sudo env DEBIAN_FRONTEND=noninteractive apt-get install -y -q gpg gpgv python3-aiohttp python3-zstandard

case "$arch" in
  armv6)
    mirror=http://archive.raspbian.org/raspbian
    keyring="$work/raspbian.gpg"
    # The fingerprint of the signing key of Raspbian, as www.raspbian.org publishes it.
    key_fingerprint=A0DA38D0D76E8B5D638872819165938D90FDDD2E
    curl -fsSL https://archive.raspbian.org/raspbian.public.key -o "$work/raspbian.key"
    if [ "$(gpg --show-keys --with-colons "$work/raspbian.key" | grep -m1 '^fpr:' | cut -d: -f10)" != "$key_fingerprint" ]; then
      echo "Unexpected Raspbian signing key" >&2
      exit 1
    fi
    gpg --dearmor < "$work/raspbian.key" > "$keyring"
    ;;
  arm)
    mirror=http://deb.debian.org/debian
    # The keys of Debian, from the package of Ubuntu. "bookworm" is also signed with the key of Debian 13, which the
    # package of Ubuntu 24.04 does not have. Its fingerprint is the one that ftp-master.debian.org publishes.
    $sudo env DEBIAN_FRONTEND=noninteractive apt-get install -y -q debian-archive-keyring
    keyring="$work/debian.gpg"
    key_fingerprint=04B54C3CDCA79751B16BC6B5225629DF75B188BD
    curl -fsSL https://ftp-master.debian.org/keys/archive-key-13.asc -o "$work/debian.key"
    if [ "$(gpg --show-keys --with-colons "$work/debian.key" | grep -m1 '^fpr:' | cut -d: -f10)" != "$key_fingerprint" ]; then
      echo "Unexpected Debian signing key" >&2
      exit 1
    fi
    gpg --dearmor < "$work/debian.key" | cat /usr/share/keyrings/debian-archive-keyring.gpg - > "$keyring"
    ;;
  *)
    echo "usage: $0 armv6|arm <directory>" >&2
    exit 1
    ;;
esac

rm -rf "$rootfs"
# The packages that "build-rootfs.sh" installs for a Debian target, without those that only CoreCLR needs.
/usr/bin/python3 -I "$script_dir/../../common/cross/install-debs.py" --force-check-gpg --keyring "$keyring" \
  --arch armhf --mirror "$mirror" --rootfsdir "$rootfs" --suite bookworm \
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
