#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Publishes the app of eng/pipelines/runtimelab/smoke-test-console for a console with the MSBuild SDK, as a user does, and
# runs it if the console has an emulator (eng/embedded/emulator). It publishes a second time with a host of its own.
#
# <packages> is a directory that eng/pipelines/runtimelab/create-sdk-packages.ps1 filled, with the package of the console.
# The toolchain of the console has to be installed. DOTNET is the .NET 11 SDK, the repository's dotnet.sh by default.
#
# Usage: test-console-app.sh <runtime identifier> <packages>
set -euo pipefail

rid="${1:?expected the runtime identifier of a console, e.g. nds}"
packages="$(cd "${2:?expected the directory with the packages}" && pwd -P)"
repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
read -r -a dotnet <<< "${DOTNET:-$repo/dotnet.sh}"

work="$repo/artifacts/console-app/$rid"
rm -rf "$work"
mkdir -p "$work"
sdk=("$packages"/GerardSmit.NativeAOT.LLVM.[0-9]*.nupkg)
version="${sdk[0]##*/GerardSmit.NativeAOT.LLVM.}"
version="${version%.nupkg}"

# Keep the build files and packages of the repository out.
for file in Directory.Build.props Directory.Build.targets Directory.Packages.props; do
    echo "<Project />" > "$work/$file"
done
cat > "$work/NuGet.config" <<XML
<configuration>
  <packageSources>
    <clear />
    <add key="console" value="$packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
XML
export NUGET_PACKAGES="$work/packages"
export MSBUILDDISABLENODEREUSE=1

case "$rid" in
    gamecube|wii) program=ConsoleSmokeTest.dol ;;
    wiiu) program=ConsoleSmokeTest.rpx ;;
    psp) program=EBOOT.PBP ;;
    vita) program=ConsoleSmokeTest.vpk ;;
    *) program="ConsoleSmokeTest.$rid" ;;
esac
if [[ "$rid" == 3ds ]]; then
    program=ConsoleSmokeTest.3dsx
fi

# publish <directory> [arguments]: publishes a copy of the app and checks that the program is the only file.
publish()
{
    local app="$work/$1"
    shift
    cp -R "$repo/eng/pipelines/runtimelab/smoke-test-console" "$app"
    sed -i "s/{VERSION}/$version/" "$app/ConsoleSmokeTest.csproj"
    (cd "$app" && "${dotnet[@]}" publish -r "$rid" "$@")
    local published="$app/bin/Release/net11.0/$rid/publish"
    if [[ "$(ls "$published")" != "$program" ]]; then
        echo "error: expected only $program in $published:" >&2
        ls -l "$published" >&2
        exit 1
    fi
    ls -l "$published"
}

publish app
publish own-host -p:OwnHost=true

if [[ -f "$repo/eng/embedded/emulator/$rid.sh" ]]; then
    bash "$repo/eng/embedded/emulator/run.sh" "$rid" "$work/app/bin/Release/net11.0/$rid/publish/$program"
fi
echo "PASS the console app for $rid"
