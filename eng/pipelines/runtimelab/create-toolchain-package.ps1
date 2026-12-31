# Makes a NuGet package with a part of a toolchain, which the MSBuild SDKs restore (src/coreclr/nativeaot/Sdk). The files are in
# the directory "tools" of the package, and the license files in its root.
[CmdletBinding(PositionalBinding=$false)]
param(
    # An archive that "tar" can extract, whose files are in one directory, or a directory with the files. The caller checks the
    # hash of what it downloads.
    [Parameter(Mandatory)][string]$Source,
    # Regular expressions for the files to take, with paths that have forward slashes.
    [Parameter(Mandatory)][string[]]$Include,
    [string[]]$Exclude = @(),
    [Parameter(Mandatory)][string]$Id,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Description,
    # The SPDX expression of the licenses, such as "Apache-2.0 WITH LLVM-exception".
    [Parameter(Mandatory)][string]$License,
    [Parameter(Mandatory)][string[]]$LicenseFiles,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Commit = $env:GITHUB_SHA
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot "package-files.ps1")
# The limit of nuget.org.
$MaximumSize = 250MB

# Adds the shared libraries in the directory "lib" that the programs load, such as libLLVM. The names of these differ for each
# system and version, and most have links with other names, so this looks for the name that is in the program.
function Add-SharedLibraries([string]$Root, [Collections.Generic.SortedDictionary[string, IO.FileInfo]]$Items)
{
    $Libraries = @(Get-ChildItem (Join-Path $Root "lib") -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '\.so(\.|$)|\.dylib$' })
    $Programs = [Collections.Generic.Queue[IO.FileInfo]]::new()
    foreach ($Path in $Items.Keys) { if ($Path -like "bin/*") { $Programs.Enqueue($Items[$Path]) } }
    while ($Libraries -and $Programs.Count)
    {
        $Program = $Programs.Dequeue()
        $Text = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($Program.FullName))
        foreach ($Library in $Libraries)
        {
            $Path = "lib/$($Library.Name)"
            if ($Items.ContainsKey($Path) -or !$Text.Contains("$($Library.Name)`0", [StringComparison]::Ordinal)) { continue }
            Write-Host "$($Program.Name) loads $Path"
            $Items[$Path] = $Library
            $Programs.Enqueue($Library)
        }
    }
}

New-Item -ItemType Directory -Force $OutputPath | Out-Null
$File = Join-Path (Resolve-Path $OutputPath).Path "$Id.$Version.nupkg"
if (Test-Path $File) { Remove-Item $File }

$Temporary = $null
try
{
    $Root = (Resolve-Path $Source).Path
    if (Test-Path $Root -PathType Leaf)
    {
        $Temporary = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "toolchain-$([Guid]::NewGuid().ToString('N'))")
        # The tar of Git takes a drive letter in the name of the archive for a host.
        Push-Location (Split-Path $Root)
        try
        {
            tar -xf (Split-Path $Root -Leaf) -C $Temporary.FullName.Replace("\", "/")
            if ($LastExitCode -ne 0) { Write-Error "Cannot extract '$Root'" }
        }
        finally { Pop-Location }
        $Directories = @(Get-ChildItem $Temporary)
        if ($Directories.Count -ne 1) { Write-Error "'$Source' does not have one directory: $($Directories.Name)" }
        $Root = $Directories[0].FullName
    }

    # A package can't have links: it gets the file that a link points to. Under two names, it would be in the package twice.
    $Names = @{}
    $Total = 0L
    $Extensions = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $Paths = [Collections.Generic.List[string]]::new()
    $WithoutExtension = [Collections.Generic.List[string]]::new()
    $Archive = [IO.Compression.ZipFile]::Open($File, "Create")
    try
    {
        $Items = [Collections.Generic.SortedDictionary[string, IO.FileInfo]]::new([StringComparer]::Ordinal)
        foreach ($Item in Get-ChildItem $Root -Recurse -File -Force -FollowSymlink)
        {
            $Path = [IO.Path]::GetRelativePath($Root, $Item.FullName).Replace("\", "/")
            if (($Include | Where-Object { $Path -match $_ }) -and !($Exclude | Where-Object { $Path -match $_ })) { $Items[$Path] = $Item }
        }
        Add-SharedLibraries $Root $Items

        foreach ($Path in $Items.Keys)
        {
            $Item = $Items[$Path]
            $Target = $Item.ResolveLinkTarget($true) ?? $Item
            if ($Target.Length -gt 1MB)
            {
                $Hash = (Get-FileHash $Target.FullName).Hash
                if ($Names[$Hash]) { Write-Error "'$Path' and '$($Names[$Hash])' are the same file ($([Math]::Round($Target.Length / 1MB)) MB). Leave one out." }
                $Names[$Hash] = $Path
            }
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($Archive, $Target.FullName, "tools/$Path", "SmallestSize") | Out-Null
            if ($Item.Extension) { $Extensions.Add($Item.Extension.TrimStart('.')) | Out-Null } else { $WithoutExtension.Add("tools/$Path") }
            $Paths.Add($Path)
            $Total += $Target.Length
        }
        foreach ($Pattern in $Include)
        {
            if (!($Paths -match $Pattern)) { Write-Error "'$Source' has no file for '$Pattern'" }
        }
        foreach ($LicenseFile in $LicenseFiles)
        {
            Add-Entry $Archive ([IO.Path]::GetFileName($LicenseFile)) (Get-Content -Raw $LicenseFile)
            $Extensions.Add([IO.Path]::GetExtension($LicenseFile).TrimStart('.')) | Out-Null
        }
        Add-PackageMetadata $Archive $Id $Version $Commit $Description -License $License -Extensions $Extensions -FilesWithoutExtension $WithoutExtension
    }
    finally
    {
        $Archive.Dispose()
    }
}
catch
{
    Remove-Item $File -ErrorAction SilentlyContinue
    throw
}
finally
{
    if ($Temporary) { Remove-Item -Recurse -Force $Temporary }
}

$Size = (Get-Item $File).Length
if ($Size -gt $MaximumSize) { Write-Error "$Id.$Version.nupkg has $([Math]::Round($Size / 1e6)) MB, and nuget.org allows 250 MB" }
Write-Host "Created $Id.$Version.nupkg: $([Math]::Round($Size / 1e6)) MB, unpacked $([Math]::Round($Total / 1e6)) MB"
