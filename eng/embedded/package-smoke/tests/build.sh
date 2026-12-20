#!/usr/bin/env bash
# Build the original NativeAOT test project without the desktop test harness.
set -euo pipefail
name=${1:?test project name}
repo="$(cd "$(dirname "$0")/../../../.." && pwd -P)"
if [[ $OSTYPE == msys* ]]; then
    repo=$(cygpath -m "$repo")
    export MSYS2_ARG_CONV_EXCL='*'
fi
dir="$repo/src/tests/nativeaot/SmokeTests/$name"
out="$repo/artifacts/package-smoke/tests"
mkdir -p "$out"
if [[ $name == UnitTests ]]; then
    "${ILASM:-ilasm}" /dll /quiet "/output=$out/LlvmBlockAccess.IL.dll" "$dir/LlvmBlockAccess.IL.il"
fi
dotnet msbuild "$dir/$name.csproj" -restore -p:Configuration=Release -p:TargetFramework=net11.0 \
    -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:EnableDefaultItems=false \
    -p:AllowUnsafeBlocks=true -p:ArtifactsPath="$out" \
    -p:CustomAfterMicrosoftCommonTargets="$repo/eng/embedded/package-smoke/tests/Console.targets"
