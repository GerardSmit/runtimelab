# Makes the packages GerardSmit.NativeAOT.LLVM.WasiSdk.<major version>.<host>: the part of the WASI SDK that a publish for wasi-wasm
# uses, from the official archives. See docs/using-nativeaot/compiling.md#choosing-the-wasi-sdk.
[CmdletBinding(PositionalBinding=$false)]
param(
    [Parameter(Mandatory)][string]$OutputPath,
    [string[]]$Rids = @("win-x64", "linux-x64", "linux-arm64", "osx-arm64"),
    # Has the archives, or gets those that are missing.
    [Parameter(Mandatory)][string]$ArchivesPath,
    # Deletes each archive after use: all of them have more than 2 GB.
    [switch]$DeleteArchives,
    # Leaves out the packages that this feed has.
    [ValidateSet("", "nuget.org", "github")][string]$MissingIn = ""
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
. (Join-Path $PSScriptRoot "ci-variables.ps1")

$ArchiveHosts = @{ "win-x64" = "x86_64-windows"; "linux-x64" = "x86_64-linux"; "linux-arm64" = "arm64-linux"; "osx-arm64" = "arm64-macos" }
# WASI preview 3 uses the C library of preview 2 (Microsoft.NETCore.Native.Wasm.targets).
$Targets = "wasm32-wasip1", "wasm32-wasip1-threads", "wasm32-wasip2"
$TargetPattern = "($($Targets -join '|'))"

New-Item -ItemType Directory -Force $OutputPath, $ArchivesPath | Out-Null
foreach ($Major in "33", "35")
{
    $SdkVersion = Get-WasiSdkVersion $Major
    $PackageVersion = Get-WasiSdkPackageVersion $Major
    foreach ($Rid in $Rids)
    {
        $Id = "GerardSmit.NativeAOT.LLVM.WasiSdk.$Major.$Rid"
        if ($MissingIn -and (& (Join-Path $PSScriptRoot "test-package-exists.ps1") -Id $Id -Version $PackageVersion -Feed $MissingIn) -eq "true")
        {
            Write-Host "$MissingIn has $Id $PackageVersion"
            continue
        }

        $Archive = Join-Path $ArchivesPath "wasi-sdk-$SdkVersion-$($ArchiveHosts[$Rid]).tar.gz"
        if (!(Test-Path $Archive))
        {
            Save-VerifiedDownload -Uri "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$Major/$(Split-Path $Archive -Leaf)" -OutFile $Archive
        }
        & (Join-Path $PSScriptRoot "create-toolchain-package.ps1") -Source $Archive -Id $Id -Version $PackageVersion -OutputPath $OutputPath `
            -Description "The part of WASI SDK $SdkVersion that the MSBuild SDK GerardSmit.NativeAOT.LLVM uses on $Rid, from https://github.com/WebAssembly/wasi-sdk. This package does not come from the WASI SDK project." `
            -License "Apache-2.0 WITH LLVM-exception AND MIT AND BSD-2-Clause AND BSD-3-Clause AND CC0-1.0" `
            -LicenseFiles (Get-ChildItem (Join-Path $PSScriptRoot "wasi-sdk-licenses") -File).FullName `
            -Include @(
                '^VERSION$'
                '^bin/clang(\.exe)?$'
                '^bin/clang\.cfg$'
                '^bin/wasm-ld(\.exe)?$'
                '^bin/wasm-component-ld(\.exe)?$'
                '^bin/llvm-ar(\.exe)?$'
                '^lib/clang/\d+/include/'
                "^lib/clang/\d+/lib/$($TargetPattern.Replace('wasm32-', 'wasm32-(unknown-)?'))/"
                "^share/wasi-sysroot/lib/$TargetPattern/"
                # Version 33 has the headers in a directory for each target, and version 35 shares most of them.
                '^share/wasi-sysroot/include/'
            ) -Exclude @(
                '/llvm-lto/'
                '^share/.*\.so$'
                '/libc\+\+experimental\.a$'
                # A publish compiles no C++, and these are 10,000 files.
                '^share/wasi-sysroot/include/(.*/)?c\+\+/'
                '^share/wasi-sysroot/include/(wasm32-wasi|wasm32-wasi-threads|wasm32-wasip3|wasm32-webp2)/'
            )
        if ($DeleteArchives) { Remove-Item $Archive }
    }
}
