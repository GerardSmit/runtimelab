#!/usr/bin/env bash
# Publishes and runs the example of docs/using-nativeaot/native-targets.md in a clean Ubuntu 24.04 container, with only the
# prerequisites that the document lists. Arguments: the directory of the packages, and the directory of a .NET SDK.
set -euo pipefail

if [ "${1:-}" != --inside ]; then
  packages=$(cd "$1" && pwd)
  sdk=$(cd "$2" && pwd)
  here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
  file=$(basename "$packages"/runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM.[0-9]*.nupkg .nupkg)
  exec docker run --rm -v "$packages:/packages:ro" -v "$sdk:/dotnet:ro" -v "$here:/source:ro" ubuntu:24.04 \
    bash /source/test-in-container.sh --inside "${file#runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM.}"
fi

export DEBIAN_FRONTEND=noninteractive
apt-get update -q
# What the .NET SDK needs, and what adding a package source needs.
apt-get install -y -q --no-install-recommends ca-certificates curl gnupg libicu74 libssl3t64 > /dev/null
# The prerequisite of the document: clang of the LLVM project.
curl -fsSL https://apt.llvm.org/llvm-snapshot.gpg.key | gpg --dearmor > /usr/share/keyrings/apt-llvm.gpg
echo "deb [signed-by=/usr/share/keyrings/apt-llvm.gpg] http://apt.llvm.org/noble/ llvm-toolchain-noble-22 main" > /etc/apt/sources.list.d/llvm.list
apt-get update -q
apt-get install -y -q --no-install-recommends clang-22 llvm-22 > /dev/null
export PATH="/usr/lib/llvm-22/bin:$PATH"

mkdir /app
cp /source/NativeHello.csproj /source/Program.cs /app
cd /app
cat > nuget.config <<'EOF'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="/packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
/dotnet/dotnet publish -r linux-x64 -c Release -o out "-p:IlcLlvmPackageVersion=$2"
output=$(./out/NativeHello)
echo "$output"
[ "$output" = "Hello from linux-x64" ]
# The SDK also restores its own compiler: check that LLVM compiled the app.
test -n "$(find obj -name 'NativeHello.data.bc')"
echo "Needs glibc $(objdump -T out/NativeHello | grep -o 'GLIBC_[0-9.]*' | sort -Vu | tail -1 | cut -d_ -f2) or later"
