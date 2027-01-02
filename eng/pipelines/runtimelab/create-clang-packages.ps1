# Makes the packages GerardSmit.NativeAOT.LLVM.Clang.<major version>.<host>: the clang that compiles native apps, from the official
# archives of LLVM. See docs/using-nativeaot/native-targets.md#prerequisites.
[CmdletBinding(PositionalBinding=$false)]
param(
    [Parameter(Mandatory)][string]$OutputPath,
    [string[]]$Rids = @("win-x64", "linux-x64", "linux-arm64", "osx-arm64"),
    # Has the archives, or gets those that are missing.
    [Parameter(Mandatory)][string]$ArchivesPath,
    # Deletes each archive after use: all of them have 6 GB.
    [switch]$DeleteArchives,
    # Downloads the packages that this feed has, instead of making them again. They are small next to the archives.
    [ValidateSet("", "nuget.org", "github")][string]$PublishedOn = ""
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
. (Join-Path $PSScriptRoot "ci-variables.ps1")

$ArchiveNames = @{
    "win-x64" = "clang+llvm-{0}-x86_64-pc-windows-msvc"
    "linux-x64" = "LLVM-{0}-Linux-X64"
    "linux-arm64" = "LLVM-{0}-Linux-ARM64"
    "osx-arm64" = "LLVM-{0}-macOS-ARM64"
}
$Tag = (Get-ToolsConfig).llvm.tag
$LlvmVersion = $Tag -replace '^llvmorg-', ''
$Major = $LlvmVersion.Split('.')[0]
$PackageVersion = Get-ClangPackageVersion

# A published version is not made again, so this fails when the targets need another file and the revision stayed the same.
function Assert-PackageFiles([string]$Package, [string[]]$Files)
{
    $Archive = [IO.Compression.ZipFile]::OpenRead($Package)
    try { $Entries = @($Archive.Entries.FullName) } finally { $Archive.Dispose() }
    $Missing = @($Files | ForEach-Object { "tools/$($_ -replace '-\d+$', '')" } | Where-Object { $_ -notin $Entries })
    if ($Missing) { Write-Error "$(Split-Path $Package -Leaf) lacks $($Missing -join ', '): raise clangPackageRevision in tools.json" }
}

New-Item -ItemType Directory -Force $OutputPath, $ArchivesPath | Out-Null
# The packages are made from another directory below.
$OutputPath = (Resolve-Path $OutputPath).Path
$ArchivesPath = (Resolve-Path $ArchivesPath).Path
foreach ($Rid in $Rids)
{
    # Only these files: an archive has all of LLVM, which is many times larger. "bin/clang" is a link to the first of them. On Linux and macOS, the C compiler
    # of the system links the app. Only Windows needs the linker, because that of Visual Studio can't read the bitcode of
    # link-time optimization. llvm-objcopy strips the symbols of the Linux apps that Zig links.
    $Files = $Rid -like "win-*" ? @("bin/clang.exe", "bin/lld-link.exe", "bin/llvm-objcopy.exe") : @("bin/clang-$Major", "bin/llvm-objcopy")
    $Id = "GerardSmit.NativeAOT.LLVM.Clang.$Major.$Rid"
    $Package = Join-Path $OutputPath "$Id.$PackageVersion.nupkg"
    if ($PublishedOn -and (& (Join-Path $PSScriptRoot "test-package-exists.ps1") -Id $Id -Version $PackageVersion -Feed $PublishedOn -SaveTo $OutputPath) -eq "true")
    {
        Assert-PackageFiles $Package $Files
        continue
    }

    $Name = $ArchiveNames[$Rid] -f $LlvmVersion
    $Archive = Join-Path $ArchivesPath "$Name.tar.xz"
    if (!(Test-Path $Archive))
    {
        Save-VerifiedDownload -Uri "https://github.com/llvm/llvm-project/releases/download/$Tag/$([Uri]::EscapeDataString("$Name.tar.xz"))" -OutFile $Archive
    }

    # The tar of Git takes a drive letter in the name of the archive for a host.
    Push-Location $ArchivesPath
    try
    {
        if (Test-Path $Name) { Remove-Item -Recurse -Force $Name }
        tar -xf "$Name.tar.xz" ($Files | ForEach-Object { "$Name/$_" })
        if ($LastExitCode -ne 0) { Write-Error "Cannot extract '$Archive'" }
        if ($Rid -notlike "win-*") { Rename-Item "$Name/bin/clang-$Major" "clang" }
        & (Join-Path $PSScriptRoot "create-toolchain-package.ps1") -Source $Name -Id $Id -Version $PackageVersion -OutputPath $OutputPath `
            -Description "The clang of LLVM $LlvmVersion that the MSBuild SDK GerardSmit.NativeAOT.LLVM compiles native apps with on $Rid, from https://github.com/llvm/llvm-project. This package does not come from the LLVM project." `
            -License "Apache-2.0 WITH LLVM-exception AND MIT AND BSD-2-Clause AND BSD-3-Clause" `
            -LicenseFiles (Join-Path $PSScriptRoot "wasi-sdk-licenses/LICENSE-llvm.txt"), (Join-Path $PSScriptRoot "clang-licenses/THIRD-PARTY-NOTICES.txt") `
            -Include ($Files | ForEach-Object { "^$([regex]::Escape(($_ -replace '-\d+$', '')))$" })
        Remove-Item -Recurse -Force $Name
    }
    finally { Pop-Location }
    Assert-PackageFiles $Package $Files
    if ($DeleteArchives) { Remove-Item $Archive }
}
