#!/usr/bin/env bash
# Publishes and runs the example of docs/using-nativeaot/native-targets.md in a clean Ubuntu 24.04 container, with only the
# prerequisites that the document lists. Arguments: the directory of the packages, with the one of clang, and the directory of a
# .NET SDK. Needs pwsh, for the packages of the MSBuild SDK.
set -euo pipefail

if [ "${1:-}" != --inside ]; then
  packages=$(cd "$1" && pwd)
  sdk=$(cd "$2" && pwd)
  here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
  file=$(basename "$packages"/runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM.[0-9]*.nupkg .nupkg)
  sdk_packages=$(mktemp -d)
  trap 'rm -rf "$sdk_packages"' EXIT
  pwsh "$here/../create-sdk-packages.ps1" -PackagesPath "$packages" -OutputPath "$sdk_packages"
  docker run --rm -v "$packages:/packages:ro" -v "$sdk_packages:/sdk-packages:ro" -v "$sdk:/dotnet:ro" -v "$here:/source:ro" ubuntu:24.04 \
    bash /source/test-in-container.sh --inside "${file#runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM.}"
  exit
fi

export DEBIAN_FRONTEND=noninteractive
apt-get update -q
# What the .NET SDK needs.
apt-get install -y -q --no-install-recommends ca-certificates libicu74 libssl3t64 > /dev/null
# The prerequisite of the document: a C++ compiler, which links the app. The clang for the code comes from the package.
apt-get install -y -q --no-install-recommends g++ > /dev/null
if command -v clang; then exit 1; fi

mkdir /app
cp /source/Program.cs /app
sed "s/{VERSION}/$2/" /source/NativeHello.csproj > /app/NativeHello.csproj
cd /app
cat > nuget.config <<'EOF'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="/packages" />
    <add key="local-sdk" value="/sdk-packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
/dotnet/dotnet publish -r linux-x64 -c Release -o out
output=$(./out/NativeHello)
echo "$output"
[ "$output" = "Hello from linux-x64" ]
# The SDK also restores its own compiler: check that LLVM compiled the app.
test -n "$(find obj -name 'NativeHello.data.bc')"
echo "Needs glibc $(objdump -T out/NativeHello | grep -o 'GLIBC_[0-9.]*' | sort -Vu | tail -1 | cut -d_ -f2) or later"
