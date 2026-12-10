# Smoke tests the NativeAOT-LLVM packages produced by the build: publishes a small application
# against them, the same way a user's project consumes them, and runs the result.
[CmdletBinding(PositionalBinding=$false)]
param(
    [ValidateSet("browser","wasi")][string]$TargetOS = "browser",
    [string]$Config = "Release",
    # Defaults to the packages produced by this repository's build.
    [string]$PackagesPath = $null,
    [string]$AppConfig = "Release"
)
$ErrorActionPreference = "Stop"

$RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
if (!$PackagesPath)
{
    $PackagesPath = Join-Path $RepoRoot "artifacts" "packages" $Config "Shipping"
}
$PackagesPath = (Resolve-Path $PackagesPath).Path

# All of the packages must have the same version; take it from the build integration package.
$IlcPackage = Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -notlike "*.symbols.nupkg" } | Select-Object -First 1
if (!$IlcPackage)
{
    Write-Error "Microsoft.DotNet.ILCompiler.LLVM package not found in '$PackagesPath'"
}
$PackageVersion = $IlcPackage.BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)
Write-Host "Testing the $TargetOS-wasm packages of version $PackageVersion from '$PackagesPath'"

# The application is built outside of the repository's build infrastructure, with its own package cache,
# so that neither the repo-level MSBuild files nor previously restored packages of the same version leak in.
$WorkDir = Join-Path $RepoRoot "artifacts" "naot-llvm-smoke-test" $TargetOS
if (Test-Path $WorkDir)
{
    Remove-Item -Recurse -Force $WorkDir
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null
Copy-Item (Join-Path $PSScriptRoot "smoke-test" "*") $WorkDir

"<Project />" > (Join-Path $WorkDir "Directory.Build.props")
"<Project />" > (Join-Path $WorkDir "Directory.Build.targets")
"<Project />" > (Join-Path $WorkDir "Directory.Packages.props")
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="packages" />
  </config>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="$PackagesPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@ > (Join-Path $WorkDir "NuGet.config")

$Dotnet = Join-Path $RepoRoot ($IsWindows ? "dotnet.cmd" : "dotnet.sh")
$PublishDir = Join-Path $WorkDir "publish"

Push-Location $WorkDir
try
{
    & $Dotnet publish SmokeTest.csproj -r "$TargetOS-wasm" -c $AppConfig -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" -bl:publish.binlog
    if ($LastExitCode -ne 0)
    {
        Write-Error "Publishing the smoke test failed"
    }

    if ($TargetOS -eq "browser")
    {
        $Node = $env:NODEJS_EXECUTABLE
        if (!$Node -and $env:EMSDK_NODE) { $Node = $env:EMSDK_NODE }
        if (!$Node -and $env:EMSDK)
        {
            $Node = Get-ChildItem (Join-Path $env:EMSDK "node") -Recurse -Include "node.exe","node" -File -ErrorAction SilentlyContinue |
                Select-Object -First 1 -ExpandProperty FullName
        }
        if (!$Node) { $Node = "node" }

        Write-Host "Running: $Node $(Join-Path $PublishDir 'SmokeTest.js')"
        $Output = & $Node (Join-Path $PublishDir "SmokeTest.js") 2>&1 | ForEach-Object { "$_" }
    }
    else
    {
        Write-Host "Running: wasmtime run -S http $(Join-Path $PublishDir 'SmokeTest.wasm')"
        $Output = & wasmtime run -S http (Join-Path $PublishDir "SmokeTest.wasm") 2>&1 | ForEach-Object { "$_" }
    }
    $ExitCode = $LastExitCode

    $Output | Write-Host
    Write-Host "Exit code: $ExitCode"

    if (($Output -notcontains "PASSED") -or ($ExitCode -ne 100))
    {
        Write-Error "The smoke test failed (expected the output to contain 'PASSED' and the exit code to be 100)"
    }
    Write-Host "The $TargetOS-wasm smoke test passed"
}
finally
{
    Pop-Location
}
