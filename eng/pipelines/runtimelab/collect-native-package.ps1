# Collects the packages that a native target on this host needs, as CI publishes them: the packages of the host job, with
# the runtime package of the native job in place of the one that only has the compiler. Checks that the package is complete.
[CmdletBinding(PositionalBinding=$false)]
param(
    # The runtime identifier of the host, which is also the target: win-x64 or linux-x64.
    [Parameter(Mandatory)][string]$Rid,
    # The packages of the host job.
    [Parameter(Mandatory)][string]$HostPackages,
    # The packages of the native job.
    [Parameter(Mandatory)][string]$NativePackages,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = "Stop"

function Get-RuntimePackage([string]$Path)
{
    $Packages = @(Get-ChildItem $Path -Filter "runtime.$Rid.Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" | Where-Object { $_.Name -notlike "*.symbols.nupkg" })
    if ($Packages.Count -ne 1) { throw "Expected one runtime.$Rid package in '$Path', found $($Packages.Count)" }
    return $Packages[0]
}

# The path and the checksum of each file in a package.
function Get-PackageFiles([IO.FileInfo]$Package)
{
    $Files = @{}
    $Zip = [IO.Compression.ZipFile]::OpenRead($Package.FullName)
    try { foreach ($Entry in $Zip.Entries) { $Files[$Entry.FullName] = $Entry.Crc32 } }
    finally { $Zip.Dispose() }
    return $Files
}

$HostPackage = Get-RuntimePackage $HostPackages
$NativePackage = Get-RuntimePackage $NativePackages
# The name has the version, which all packages of a build share.
if ($HostPackage.Name -ne $NativePackage.Name) { throw "The native package '$($NativePackage.Name)' does not belong to '$($HostPackage.Name)'" }

$HostFiles = Get-PackageFiles $HostPackage
$NativeFiles = Get-PackageFiles $NativePackage

$Library = $Rid.StartsWith("win-") ? "Runtime.Llvm.lib" : "libRuntime.Llvm.a"
foreach ($File in $Library, "System.Private.CoreLib.dll", "llvm/System.Private.CoreLib.dll")
{
    $Path = "runtimes/$Rid/native-hidden/$File"
    if (!$NativeFiles.ContainsKey($Path)) { throw "'$($NativePackage.Name)' has no '$Path'" }
}

# The WebAssembly tests ran with the compiler of the host package, so the published one has to be the same.
$Tools = @($HostFiles.Keys | Where-Object { $_.StartsWith("tools/") })
if (!$Tools) { throw "'$($HostPackage.Name)' has no compiler" }
foreach ($Path in $Tools)
{
    if ($NativeFiles[$Path] -ne $HostFiles[$Path]) { throw "'$Path' is not the same in the host and the native package" }
}

New-Item -ItemType Directory -Force $Output | Out-Null
Get-ChildItem $HostPackages -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" | Copy-Item -Destination $Output
Copy-Item $NativePackage.FullName $Output

$Added = $NativePackage.Length - $HostPackage.Length
Write-Host ("{0}: {1:N0} MB, {2:N0} MB more than the package with only the compiler" -f $NativePackage.Name, ($NativePackage.Length / 1MB), ($Added / 1MB))
