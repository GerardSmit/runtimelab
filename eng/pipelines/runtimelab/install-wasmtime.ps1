[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$InstallDir,
    [switch]$CI
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

. $PSScriptRoot/ci-variables.ps1

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Set-Location $InstallDir

# Use the same wasmtime version as the rest of the repository.
$UsePreRelease = $false
$WasmtimeVersion = $UsePreRelease ? "dev" : "v$(Get-RepoToolVersion "src/mono/wasi/wasmtime-version.txt")"

if ($IsWindows)
{
    $WasmtimeBaseName = "wasmtime-$WasmtimeVersion-x86_64-windows"
    $WasmtimeArchive = "$WasmtimeBaseName.zip"
}
else
{
    $WasmtimeBaseName = "wasmtime-$WasmtimeVersion-x86_64-linux"
    $WasmtimeArchive = "$WasmtimeBaseName.tar.xz"
}

Invoke-WebRequest -Uri https://github.com/bytecodealliance/wasmtime/releases/download/$WasmtimeVersion/$WasmtimeArchive -OutFile $WasmtimeArchive
if ($IsWindows)
{
    Expand-Archive -LiteralPath $WasmtimeArchive -DestinationPath .
}
else
{
    tar -xf $WasmtimeArchive
}

if ($CI)
{
    Add-CIPath "$pwd/$WasmtimeBaseName"
}
