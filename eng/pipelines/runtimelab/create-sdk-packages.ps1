# Makes the packages for nuget.org from the packages of the build: the same files with ids that start with
# "GerardSmit.NativeAOT.LLVM" (nuget.org reserves "Microsoft."), and the MSBuild SDKs that reference them.
#
#   Microsoft.DotNet.ILCompiler.LLVM                 GerardSmit.NativeAOT.LLVM.Build
#   Microsoft.DotNet.ILCompiler.LLVM.AspNetCore      GerardSmit.NativeAOT.LLVM.AspNetCore
#   Microsoft.DotNet.ILCompiler.LLVM.Wasi            GerardSmit.NativeAOT.LLVM.Wasi
#   runtime.<rid>.Microsoft.DotNet.ILCompiler.LLVM   GerardSmit.NativeAOT.LLVM.Runtime.<rid>
#
# and from the SDKs of the consoles (nativeaot-llvm-embedded.yml):
#
#   nativeaot-llvm-sdk-<console>.tar.gz              GerardSmit.NativeAOT.LLVM.Runtime.<console>
#
# See docs/using-nativeaot/compiling.md.
[CmdletBinding(PositionalBinding=$false)]
param(
    # The packages of the build. Those that are missing are left out.
    [Parameter(Mandatory)][string]$PackagesPath,
    [Parameter(Mandatory)][string]$OutputPath,
    # The directory with the SDKs of the consoles, if there are any.
    [string]$ConsoleSdksPath = $null,
    # Only the packages of the runtime identifiers, for a job that builds one of them.
    [switch]$RuntimeOnly
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$Prefix = "GerardSmit.NativeAOT.LLVM"
$OldId = "Microsoft.DotNet.ILCompiler.LLVM"
$RepositoryUrl = "https://github.com/GerardSmit/runtimelab"
$Notice = "This is not an official Microsoft package."
# The machines that the compiler runs on, and the targets that have a runtime package.
$HostRids = "win-x64", "linux-x64", "linux-arm64", "osx-arm64"
$Rids = $HostRids + "win-x86", "browser-wasm", "wasi-wasm"
# The Emscripten packages of .NET for the target browser-wasm, with the versions that build the runtime (eng/AcquireEmscriptenSdk.targets).
# The jobs that publish only check out some directories, and the files directly in eng are always there.
function Get-PinnedVersion([string]$File, [string]$Property)
{
    $Path = [IO.Path]::GetFullPath("../../../eng/$File", $PSScriptRoot)
    return "$(([xml](Get-Content -Raw $Path)).SelectSingleNode("//*[local-name()='$Property']").InnerText)".Trim()
}
$EmscriptenVersion = Get-PinnedVersion "Versions.props" "EmsdkVersion"
$EmscriptenPackageVersion = Get-PinnedVersion "Version.Details.props" "MicrosoftNETRuntimeEmscriptenInternalPackageVersion"
if (!$EmscriptenVersion -or !$EmscriptenPackageVersion) { Write-Error "Cannot find the version of the Emscripten packages" }
# The runtime identifier of each console, and its name in eng/embedded.
$Consoles = [ordered]@{ "nds" = "nds"; "3ds" = "horizon"; "gamecube" = "gamecube"; "wii" = "wii"; "wiiu" = "wiiu"; "psp" = "psp"; "vita" = "vita" }

$SdkSource = [IO.Path]::GetFullPath("../../../src/coreclr/nativeaot/Sdk", $PSScriptRoot)
$PackagesPath = (Resolve-Path $PackagesPath).Path
New-Item -ItemType Directory -Force $OutputPath | Out-Null
$OutputPath = (Resolve-Path $OutputPath).Path

function Get-NewId([string]$Id)
{
    if ($Id -eq $OldId) { return "$Prefix.Build" }
    if ($Id -match "^$([regex]::Escape($OldId))\.(AspNetCore|Wasi)$") { return "$Prefix.$($Matches[1])" }
    if ($Id -match "^runtime\.(.+)\.$([regex]::Escape($OldId))$") { return "$Prefix.Runtime.$($Matches[1])" }
    throw "Unknown package '$Id'"
}

function Read-Entry([IO.Compression.ZipArchiveEntry]$Entry)
{
    $Reader = [IO.StreamReader]::new($Entry.Open())
    try { return $Reader.ReadToEnd() } finally { $Reader.Dispose() }
}

function Add-Entry([IO.Compression.ZipArchive]$Archive, [string]$Name, [string]$Text)
{
    $Writer = [IO.StreamWriter]::new($Archive.CreateEntry($Name).Open(), [Text.UTF8Encoding]::new($false))
    try { $Writer.Write($Text) } finally { $Writer.Dispose() }
}

# Replaces an entry, under a new name when there is one.
function Set-Entry([IO.Compression.ZipArchive]$Archive, [IO.Compression.ZipArchiveEntry]$Entry, [string]$Text, [string]$Name = $Entry.FullName)
{
    $Entry.Delete()
    Add-Entry $Archive $Name $Text
}

function ConvertTo-NewNuspec([string]$Text, [string]$Id)
{
    $Nuspec = [xml]$Text
    $Metadata = $Nuspec.package.metadata
    foreach ($Name in "owners", "icon", "iconUrl", "licenseUrl", "releaseNotes", "serviceable", "title")
    {
        $Node = $Metadata.SelectSingleNode("*[local-name()='$Name']")
        if ($Node) { $Metadata.RemoveChild($Node) | Out-Null }
    }
    $Metadata.id = $Id
    $Metadata.authors = "Gerard Smit"
    $Metadata.projectUrl = $RepositoryUrl
    $Metadata.description = "$($Metadata.description.TrimEnd(".")). $Notice $(if ($Id -match '\.(Build|Runtime\..+)$') { "The MSBuild SDK $Prefix references it." })".Trim()
    $Metadata.repository.SetAttribute("url", $RepositoryUrl)
    $Metadata.repository.RemoveAttribute("branch")
    return $Nuspec
}

function Convert-Package([IO.FileInfo]$Package)
{
    # The archive is changed in place, so that the large files in it are not compressed again.
    $Temporary = Join-Path $OutputPath "$([Guid]::NewGuid()).tmp"
    Copy-Item $Package.FullName $Temporary
    $Archive = [IO.Compression.ZipFile]::Open($Temporary, "Update")
    try
    {
        $NuspecEntry = $Archive.Entries | Where-Object { $_.FullName -notmatch "/" -and $_.Name -like "*.nuspec" }
        $Text = Read-Entry $NuspecEntry
        $Id = ([xml]$Text).package.metadata.id
        $NewId = Get-NewId $Id
        $Nuspec = ConvertTo-NewNuspec $Text $NewId
        $Version = $Nuspec.package.metadata.version
        Set-Entry $Archive $NuspecEntry $Nuspec.OuterXml "$NewId.nuspec"

        # The entries are changed in the loop, so they are listed first.
        foreach ($Entry in @($Archive.Entries))
        {
            $Name = $Entry.FullName
            if ($Name -eq "_rels/.rels")
            {
                Set-Entry $Archive $Entry (Read-Entry $Entry).Replace("/$Id.nuspec", "/$NewId.nuspec")
            }
            elseif ($Name -like "package/services/metadata/*")
            {
                # The same data as the nuspec, which NuGet does not read.
                $Properties = [xml](Read-Entry $Entry)
                $Properties.coreProperties.creator = "Gerard Smit"
                $Properties.coreProperties.description = $Nuspec.package.metadata.description
                $Properties.coreProperties.identifier = $NewId
                Set-Entry $Archive $Entry $Properties.OuterXml
            }
            elseif ($Name -eq "Icon.png")
            {
                $Entry.Delete()
            }
            elseif ($Name -eq "runtime.json")
            {
                # Only the runtime identifiers that have a package: restore fails for the others.
                $Runtimes = [ordered]@{}
                foreach ($Rid in $Rids)
                {
                    $Runtimes[$Rid] = [ordered]@{ "#import" = @(); $NewId = [ordered]@{ "$Prefix.Runtime.$Rid" = "[$Version]" } }
                }
                Set-Entry $Archive $Entry (ConvertTo-Json -Depth 9 @{ runtimes = $Runtimes })
            }
            elseif ($Name -eq "PACKAGE.md")
            {
                Set-Entry $Archive $Entry "$((Read-Entry $Entry).Replace($Id, $NewId).Replace("Use the version of the ``$OldId`` package.", "Use the version of the MSBuild SDK ``$Prefix``.").TrimEnd())`n`n$Notice`n"
            }
            elseif ($Name -match "^build(Transitive)?/$([regex]::Escape($Id))\.(props|targets)$" -and $Id -ne $OldId)
            {
                # NuGet imports the files that have the name of the package.
                Set-Entry $Archive $Entry (Read-Entry $Entry) "buildTransitive/$NewId.$($Matches[2])"
            }
            elseif ($Id -eq $OldId -and $Name -match "^build/.*\.(targets|cs)$")
            {
                # The messages that name packages.
                $Old = Read-Entry $Entry
                $New = $Old -replace "$([regex]::Escape($OldId))\.(AspNetCore|Wasi)\b", "$Prefix.`$1" -replace "$([regex]::Escape($OldId)) (package|version)", "$NewId `$1"
                if ($New -cne $Old) { Set-Entry $Archive $Entry $New }
            }
        }

        if ($Id -eq $OldId)
        {
            Add-Entry $Archive "build/$NewId.props" @"
<Project>
  <PropertyGroup>
    <IlcLlvmRuntimePackagePrefix>$Prefix.Runtime.</IlcLlvmRuntimePackagePrefix>
  </PropertyGroup>
  <Import Project="$OldId.props" />
</Project>
"@
            Add-Entry $Archive "build/$NewId.targets" @"
<Project>
  <!-- An app for a console has the targets of the MSBuild SDK. -->
  <Import Project="$OldId.targets" Condition="'`$(NativeAotLlvmConsole)' == ''" />
</Project>
"@
        }
    }
    finally
    {
        $Archive.Dispose()
    }
    Move-Item -Force $Temporary (Join-Path $OutputPath "$NewId.$Version.nupkg")
    Write-Host "Created $NewId.$Version.nupkg"
    return $Nuspec.package.metadata
}

# Adds the two files that NuGet writes for each package, and the nuspec with the metadata "$Extra".
function Add-PackageMetadata([IO.Compression.ZipArchive]$Archive, [string]$Id, [string]$Version, [string]$Commit, [string]$Description, [string]$Extra, [string[]]$Extensions)
{
    $Types = ($Extensions | Where-Object { $_ } | ForEach-Object { "  <Default Extension=`"$_`" ContentType=`"application/octet`" />" }) -join "`n"
    Add-Entry $Archive "[Content_Types].xml" @"
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
  <Default Extension="nuspec" ContentType="application/octet" />
$Types
</Types>
"@
    Add-Entry $Archive "_rels/.rels" @"
<?xml version="1.0" encoding="utf-8"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/$Id.nuspec" Id="R1" />
</Relationships>
"@
    Add-Entry $Archive "$Id.nuspec" @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$Id</id>
    <version>$Version</version>
    <authors>Gerard Smit</authors>
    <license type="expression">MIT</license>
    <projectUrl>$RepositoryUrl</projectUrl>
    <description>$Description $Notice</description>
    $Extra
    <repository type="git" url="$RepositoryUrl" commit="$Commit" />
  </metadata>
</package>
"@
}

function New-SdkPackage([string]$Id, [string]$BaseSdk, [string]$Description, [string]$Version, [string]$Commit)
{
    $File = Join-Path $OutputPath "$Id.$Version.nupkg"
    if (Test-Path $File) { Remove-Item $File }
    $Archive = [IO.Compression.ZipFile]::Open($File, "Create")
    try
    {
        Add-PackageMetadata $Archive $Id $Version $Commit $Description -Extensions "props", "targets", "md" -Extra @"
<readme>README.md</readme>
    <tags>MSBuildSdk NativeAOT LLVM WebAssembly WASI</tags>
    <packageTypes>
      <packageType name="MSBuildSdk" />
    </packageTypes>
"@
        Add-Entry $Archive "README.md" (Get-Content -Raw (Join-Path $SdkSource "README.md")).Replace("{VERSION}", $Version)
        foreach ($Name in "Sdk.props", "Sdk.targets", "NativeAotLlvm.targets", "NativeAotLlvm.Emscripten.targets", "NativeAotLlvm.Console.props", "NativeAotLlvm.Console.targets")
        {
            Add-Entry $Archive "Sdk/$Name" (Get-Content -Raw (Join-Path $SdkSource $Name))
        }
        # The lists start and end with ";", so that a condition can look for ";<rid>;".
        Add-Entry $Archive "Sdk/NativeAotLlvm.Version.props" @"
<Project>
  <PropertyGroup>
    <NativeAotLlvmSdkName>$Id</NativeAotLlvmSdkName>
    <NativeAotLlvmBaseSdk>$BaseSdk</NativeAotLlvmBaseSdk>
    <NativeAotLlvmVersion>$Version</NativeAotLlvmVersion>
    <NativeAotLlvmTargetFramework>net$($Version -replace '^(\d+\.\d+)\..*$', '$1')</NativeAotLlvmTargetFramework>
    <NativeAotLlvmEmscriptenVersion>$EmscriptenVersion</NativeAotLlvmEmscriptenVersion>
    <NativeAotLlvmEmscriptenPackageVersion>$EmscriptenPackageVersion</NativeAotLlvmEmscriptenPackageVersion>
    <NativeAotLlvmHostRuntimeIdentifiers>;$($HostRids -join ';');</NativeAotLlvmHostRuntimeIdentifiers>
    <NativeAotLlvmRuntimeIdentifiers>;$($Rids -join ';');</NativeAotLlvmRuntimeIdentifiers>
    <NativeAotLlvmConsoleRuntimeIdentifiers>;$($Consoles.Keys -join ';');</NativeAotLlvmConsoleRuntimeIdentifiers>
  </PropertyGroup>
</Project>
"@
    }
    finally
    {
        $Archive.Dispose()
    }
    Write-Host "Created $Id.$Version.nupkg"
}

# The runtime of a console: its SDK, the tools that the build runs on the linked program, and the default host.
function New-ConsolePackage([string]$Rid, [IO.FileInfo]$Sdk, [string]$Version, [string]$Commit)
{
    $Id = "$Prefix.Runtime.$Rid"
    $File = Join-Path $OutputPath "$Id.$Version.nupkg"
    if (Test-Path $File) { Remove-Item $File }
    $Archive = [IO.Compression.ZipFile]::Open($File, "Create")
    $Tar = [Formats.Tar.TarReader]::new([IO.Compression.GZipStream]::new($Sdk.OpenRead(), [IO.Compression.CompressionMode]::Decompress))
    try
    {
        $Extensions = [Collections.Generic.HashSet[string]]::new([string[]]("py", "c"), [StringComparer]::OrdinalIgnoreCase)
        while ($TarEntry = $Tar.GetNextEntry())
        {
            if ($TarEntry.EntryType -notin [Formats.Tar.TarEntryType]::RegularFile, [Formats.Tar.TarEntryType]::V7RegularFile) { continue }
            $Name = $TarEntry.Name -replace '^\./', ''
            # NuGet leaves out files that start with a dot. The stamp of the libraries is only for building them.
            if ([IO.Path]::GetFileName($Name).StartsWith('.')) { continue }
            $Extensions.Add([IO.Path]::GetExtension($Name).TrimStart('.')) | Out-Null
            $Target = $Archive.CreateEntry("sdk/$Name").Open()
            try { if ($TarEntry.DataStream) { $TarEntry.DataStream.CopyTo($Target) } } finally { $Target.Dispose() }
        }
        Add-PackageMetadata $Archive $Id $Version $Commit "The NativeAOT-LLVM runtime for apps that the MSBuild SDK $Prefix compiles for $Rid." -Extensions $Extensions
        foreach ($Path in "eng/embedded/package-smoke/specialize-arm-unwind.py", "eng/embedded/validate-instructions.py")
        {
            Add-Entry $Archive "tools/$([IO.Path]::GetFileName($Path))" (Get-Content -Raw ([IO.Path]::GetFullPath("../../../$Path", $PSScriptRoot)))
        }
        Add-Entry $Archive "host/host.c" (Get-Content -Raw (Join-Path $SdkSource "Console/host.c"))
    }
    finally
    {
        $Tar.Dispose()
        $Archive.Dispose()
    }
    Write-Host "Created $Id.$Version.nupkg"
}

$Packages = @(Get-ChildItem $PackagesPath -Filter "*.nupkg" |
    Where-Object { $_.Name -match "(^|\.)$([regex]::Escape($OldId))(\.AspNetCore|\.Wasi)?\.\d" -and $_.Name -notlike "*.symbols.nupkg" -and (!$RuntimeOnly -or $_.Name -like "runtime.*") })
if (!$Packages) { Write-Error "There are no NativeAOT-LLVM packages in '$PackagesPath'" }
$Metadata = @($Packages | ForEach-Object { Convert-Package $_ })
$Versions = @($Metadata.version | Select-Object -Unique)
if ($Versions.Count -ne 1) { Write-Error "The packages have different versions: $Versions" }

if (!$RuntimeOnly)
{
    $Commit = $Metadata[0].repository.commit
    New-SdkPackage $Prefix "Microsoft.NET.Sdk" "MSBuild SDK that compiles .NET apps with NativeAOT and LLVM to WebAssembly (browser and WASI), Windows, Linux and macOS. Builds on Microsoft.NET.Sdk." $Versions[0] $Commit
    New-SdkPackage "$Prefix.Web" "Microsoft.NET.Sdk.Web" "MSBuild SDK that compiles ASP.NET Core apps with NativeAOT and LLVM to WebAssembly (browser and WASI), Windows, Linux and macOS. Builds on Microsoft.NET.Sdk.Web." $Versions[0] $Commit
    New-SdkPackage "$Prefix.BlazorWebAssembly" "Microsoft.NET.Sdk.BlazorWebAssembly" "MSBuild SDK that compiles Blazor WebAssembly apps with NativeAOT and LLVM. Builds on Microsoft.NET.Sdk.BlazorWebAssembly." $Versions[0] $Commit

    if ($ConsoleSdksPath)
    {
        foreach ($Rid in $Consoles.Keys)
        {
            $Sdks = @(Get-ChildItem $ConsoleSdksPath -Recurse -File | Where-Object { $_.Name -match "^nativeaot-llvm-sdk-$($Consoles[$Rid])(-\d.*)?\.tar\.gz$" })
            if ($Sdks.Count -gt 1) { Write-Error "There is more than one SDK for ${Rid}: $Sdks" }
            if ($Sdks) { New-ConsolePackage $Rid $Sdks[0] $Versions[0] $Commit }
        }
    }
}
