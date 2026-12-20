#!/usr/bin/env bash
# Installs what building and testing native LLVM targets needs on Ubuntu (x64 or arm64): the build prerequisites of
# the runtime and libraries, and clang/lld of the LLVM major version of the JIT (tools.json), whose bitcode clang must
# read. clang comes from apt.llvm.org, the LLVM project's packages, as "clang"/"lld" on the path.
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
major=$(python3 -c "import json,sys; print(json.load(open(sys.argv[1]))['llvm']['tag'].removeprefix('llvmorg-').split('.')[0])" "$script_dir/tools.json")
codename=$(. /etc/os-release && echo "$VERSION_CODENAME")
sudo=$(command -v sudo || true)

# The fingerprint of the apt.llvm.org signing key.
key_fingerprint=6084F3CF814B57C1CF12EFD515CF4D18AF4F7421
curl -fsSL https://apt.llvm.org/llvm-snapshot.gpg.key -o /tmp/llvm-snapshot.gpg.key
if ! gpg --show-keys --with-colons /tmp/llvm-snapshot.gpg.key | grep -q "^fpr:::::::::$key_fingerprint:"; then
  echo "Unexpected apt.llvm.org signing key" >&2
  exit 1
fi
gpg --dearmor < /tmp/llvm-snapshot.gpg.key | $sudo tee /usr/share/keyrings/apt-llvm.gpg > /dev/null
echo "deb [signed-by=/usr/share/keyrings/apt-llvm.gpg] http://apt.llvm.org/$codename/ llvm-toolchain-$codename-$major main" |
  $sudo tee /etc/apt/sources.list.d/apt-llvm.list > /dev/null

$sudo apt-get update -q
$sudo env DEBIAN_FRONTEND=noninteractive apt-get install -y -q \
  cmake ninja-build libicu-dev libssl-dev libkrb5-dev zlib1g-dev liblttng-ust-dev libunwind-dev \
  "clang-$major" "lld-$major" "llvm-$major"

for tool in clang clang++ lld ld.lld llvm-ar llvm-nm llvm-objcopy llvm-objdump llvm-readobj llvm-strip llvm-ranlib; do
  $sudo ln -sf "/usr/bin/$tool-$major" "/usr/local/bin/$tool"
done
clang --version
