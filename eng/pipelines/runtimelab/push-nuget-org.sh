#!/usr/bin/env bash
# Pushes the packages in a directory to nuget.org, with the key in NUGET_API_KEY. A package that nuget.org already has is
# skipped, so the job can run again after a failure.
set -euo pipefail
shopt -s nullglob

directory="$1"
# The packages of the MSBuild SDKs come last: a project can use them once the packages they reference are there.
packages=("$directory"/GerardSmit.NativeAOT.LLVM.{WasiSdk,Clang}.[0-9]*.nupkg
          "$directory"/GerardSmit.NativeAOT.LLVM.{Runtime,Build,AspNetCore,Wasi}.*.nupkg
          "$directory"/GerardSmit.NativeAOT.LLVM.{Web,BlazorWebAssembly}.*.nupkg
          "$directory"/GerardSmit.NativeAOT.LLVM.[0-9]*.nupkg)
all=("$directory"/*.nupkg)
if [ ${#packages[@]} -eq 0 ] || [ ${#packages[@]} -ne ${#all[@]} ]; then
  echo "::error::Expected only GerardSmit.NativeAOT.LLVM packages in '$directory', found: ${all[*]:-none}"
  exit 1
fi

for package in "${packages[@]}"; do
  if ! dotnet nuget push "$package" --source https://api.nuget.org/v3/index.json --api-key "$NUGET_API_KEY" --skip-duplicate --timeout 1200; then
    echo "::error::nuget.org did not take $(basename "$package"). Packages before it are published. Run this job again when the problem is solved: it skips those."
    exit 1
  fi
done
