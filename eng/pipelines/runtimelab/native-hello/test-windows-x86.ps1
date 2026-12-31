# Publishes native-hello for win-x86 from the packages, with nothing else of this repository, and checks that the app
# runs as a 32-bit process. Needs the prerequisites of docs/using-nativeaot/native-targets.md, which has no clang.
[CmdletBinding(PositionalBinding=$false)]
param(
    # The build integration package, the compiler package of win-x64, the runtime package of win-x86 and the package of clang.
    [Parameter(Mandatory)][string]$PackagesPath,
    [string]$Dotnet = "dotnet",
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "native-hello-x86")
)
$ErrorActionPreference = "Stop"
$PackagesPath = (Resolve-Path $PackagesPath).Path

# The names of the other packages start with the same words, but no number follows them.
$IlcPackages = @(Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -match "^Microsoft\.DotNet\.ILCompiler\.LLVM\.\d" -and $_.Name -notlike "*.symbols.nupkg" })
if ($IlcPackages.Count -ne 1) { throw "Expected one Microsoft.DotNet.ILCompiler.LLVM package in '$PackagesPath', found $($IlcPackages.Count)" }
$Version = $IlcPackages[0].BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)

if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
# The project is in a subdirectory, so that its default items don't pick up the sources in the package cache.
$AppDir = Join-Path $WorkDir "app"
New-Item -ItemType Directory -Force $AppDir | Out-Null
Copy-Item (Join-Path $PSScriptRoot "Program.cs") $AppDir
(Get-Content -Raw (Join-Path $PSScriptRoot "NativeHello.csproj")).Replace("{VERSION}", $Version) > (Join-Path $AppDir "NativeHello.csproj")
$SdkPackagesPath = Join-Path $WorkDir "sdk-packages"
& (Join-Path $PSScriptRoot "../create-sdk-packages.ps1") -PackagesPath $PackagesPath -OutputPath $SdkPackagesPath
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="$PackagesPath" />
    <add key="local-nativeaot-llvm-sdk" value="$SdkPackagesPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@ > (Join-Path $WorkDir "NuGet.config")

# A cache of its own: every build has the same development version, and an earlier one must not be used.
$env:NUGET_PACKAGES = Join-Path $WorkDir "packages"
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

Push-Location $AppDir
try
{
    # The project does not name the win-x86 package: restore takes it from the runtime.json of the build integration package.
    & $Dotnet publish NativeHello.csproj -r win-x86 -c Release -o publish
    if ($LASTEXITCODE -ne 0) { throw "Publishing failed" }

    # The SDK also restores its own compiler. A successful publish can silently use that one.
    if (!(Get-ChildItem obj -Recurse -Filter "NativeHello.data.bc" -File)) { throw "Publishing did not produce LLVM bitcode" }
    # The machine can have a clang too.
    if (!(Get-ChildItem obj -Recurse -Filter "NativeHello.clang.txt" -File | Select-String 'gerardsmit\.nativeaot\.llvm\.clang\.' -Quiet)) { throw "Publishing did not use the clang of the package" }

    $App = Join-Path $AppDir "publish" "NativeHello.exe"
    $Header = [IO.File]::ReadAllBytes($App)
    $Machine = [BitConverter]::ToUInt16($Header, [BitConverter]::ToInt32($Header, 0x3c) + 4)
    if ($Machine -ne 0x14c) { throw ("'{0}' is not an x86 executable: its machine type is 0x{1:x}" -f $App, $Machine) }

    $Output = & $App
    Write-Host $Output
    if ($LASTEXITCODE -ne 0 -or $Output -ne "Hello from win-x86") { throw "The app failed with exit code $LASTEXITCODE" }
    Write-Host "The x86 app built from the packages of version $Version ran"
}
finally
{
    Pop-Location
}
