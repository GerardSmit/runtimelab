#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Publishes a test for a console with the MSBuild SDK, as a user publishes an app. Smoke.targets adds the host and the
# checks of the tests.
#
# <test> is PackageSmoke, a project of tests/<test>, Entities (eng/embedded/overlays/test) or a NativeAOT smoke test of
# src/tests/nativeaot/SmokeTests. <packages> is a directory that eng/pipelines/runtimelab/create-sdk-packages.ps1 filled,
# with the package of the console, whose toolchain has to be installed. DOTNET is the .NET 11 SDK, the repository's
# dotnet.sh by default. ILC and SDK are a compiler and an aotsdk directory to use in place of those of the packages.
#
# The program is in OUT (artifacts/package-smoke/<console>/<test> by default), and OUT/native has the objects, the ELF,
# the map and the other files of the build. OUT/src is the copy of the project, where the sources can be changed before
# publishing again. Further arguments go to dotnet.
#
# Usage: publish.sh <runtime identifier> <packages> <test> [arguments]
set -euo pipefail

rid="${1:?expected the runtime identifier of a console, e.g. nds}"
packages="$(cd "${2:?expected the directory with the packages}" && pwd -P)"
test="${3:?expected a test, e.g. PackageSmoke}"
shift 3
smoke="$(cd "$(dirname "$0")" && pwd -P)"
repo="$(cd "$smoke/../../.." && pwd -P)"
read -r -a dotnet <<< "${DOTNET:-$repo/dotnet.sh}"
out="${OUT:-$repo/artifacts/package-smoke/$rid/$test}"
mkdir -p "$out/src"
out="$(cd "$out" && pwd -P)"

sdk=("$packages"/GerardSmit.NativeAOT.LLVM.[0-9]*.nupkg)
[[ -f ${sdk[0]} ]] || { echo "error: no package of the MSBuild SDK in $packages" >&2; exit 1; }
version="${sdk[0]##*/GerardSmit.NativeAOT.LLVM.}"
version="${version%.nupkg}"

# The sources, and the project in them. Copies keep their times, so that a second publish only redoes what changed.
arguments=()
case "$test" in
    PackageSmoke) source="$smoke" project=PackageSmoke.csproj ;;
    Entities) source="$repo/eng/embedded/overlays/test" project=Entities.csproj ;;
    *)
        if [[ -f "$smoke/tests/$test/$test.csproj" ]]; then
            source="$smoke/tests" project="$test/$test.csproj"
        elif [[ -d "$repo/src/tests/nativeaot/SmokeTests/$test" ]]; then
            source="$repo/src/tests/nativeaot/SmokeTests" project="$test/$test.csproj"
            # What the test build of the repository sets for these projects.
            props="<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework><EnableDefaultItems>false</EnableDefaultItems>"
            props+="<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup></Project>"
            echo "$props" > "$out/src/Directory.Build.props.new"
            arguments+=("-p:CustomBeforeMicrosoftCommonTargets=$smoke/tests/Console.targets")
            if [[ $test == UnitTests ]]; then
                "${ILASM:-ilasm}" -dll -quiet "-output=$out/LlvmBlockAccess.IL.dll" "$source/UnitTests/LlvmBlockAccess.IL.il"
                arguments+=("-p:SmokeILAssembly=$out/LlvmBlockAccess.IL.dll")
            fi
        else
            echo "error: there is no test $test" >&2
            exit 1
        fi ;;
esac
cp -Rp "$source/." "$out/src/"
if [[ -f "$out/src/Directory.Build.props.new" ]]; then mv "$out/src/Directory.Build.props.new" "$out/src/Directory.Build.props"; fi
sed -i "s|<Project Sdk=\"[^\"]*\"|<Project Sdk=\"GerardSmit.NativeAOT.LLVM/$version\"|" "$out/src/$project"
touch -r "$source/$project" "$out/src/$project"

# Keep the build files of the repository out.
for file in Directory.Build.props Directory.Build.targets Directory.Packages.props; do
    [[ -f "$out/src/$file" ]] || echo "<Project />" > "$out/src/$file"
done
cat > "$out/src/NuGet.config" <<XML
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
# The tests share the packages. Newer ones of the same version replace the unpacked ones.
export NUGET_PACKAGES="$repo/artifacts/package-smoke/nuget"
if [[ "${sdk[0]}" -nt "$NUGET_PACKAGES/.restored" ]]; then
    rm -rf "$NUGET_PACKAGES"/gerardsmit.nativeaot.llvm*
fi
mkdir -p "$NUGET_PACKAGES"
export MSBUILDDISABLENODEREUSE=1

# The settings that name files can be relative to the current directory.
for variable in NDS_DRIVER NDS_NITROFS OVERLAY_RULES ILC SDK; do
    if [[ -n ${!variable:-} ]]; then export "$variable=$(realpath "${!variable}")"; fi
done
arguments+=("-p:RepositoryRoot=$repo/")
if [[ -n ${ILC:-} ]]; then arguments+=("-p:NativeAotLlvmConsoleIlcPath=$ILC"); fi
if [[ -n ${SDK:-} ]]; then arguments+=("-p:NativeAotLlvmConsoleRuntimePath=$SDK"); fi

project="$out/src/$project"
native="$(dirname "$project")/obj/Release/net11.0/$rid/native"
published="$(dirname "$project")/bin/Release/net11.0/$rid/publish"
ln -sfn "$native" "$out/native"
cd "$(dirname "$project")"
if [[ ${OVERLAY_MODE:-} == Plan ]]; then
    "${dotnet[@]}" msbuild "$project" -restore "-t:Build;PlanOverlays" -p:Configuration=Release -p:PublishAot=true \
        "-p:RuntimeIdentifier=$rid" "${arguments[@]}" "$@"
    exit 0
fi
if ! "${dotnet[@]}" publish "$project" -r "$rid" "${arguments[@]}" "$@" 2>&1 | tee "$out/publish.log"; then
    if grep -Eq 'region .lma9. overflowed' "$out/publish.log"; then
        echo "OVL100 ARM9 boot image exceeds linker capacity" >&2
    fi
    if grep -Eq 'region .main. overflowed' "$out/publish.log"; then
        echo "OVL110 ARM9 resident allocations exceed main RAM" >&2
    fi
    exit 1
fi
touch "$NUGET_PACKAGES/.restored"

# The one file that the console runs, under a name that does not depend on the test.
programs=("$published"/*)
[[ ${#programs[@]} == 1 ]] || { echo "error: expected one file in $published" >&2; ls -l "$published" >&2; exit 1; }
program="$(basename "${programs[0]}")"
case "$rid" in
    psp) name=EBOOT.PBP ;;
    *) name="app.${program##*.}" ;;
esac
cp -f "${programs[0]}" "$out/$name"
cp -f "${programs[0]}" "$native/$name"
echo "Published $out/$name"
