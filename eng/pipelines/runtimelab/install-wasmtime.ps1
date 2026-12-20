[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$InstallDir,
    [switch]$CI,
    # TODO-LLVM: pins wasmtime for wasi-threads; remove once the current wasmtime supports WASI threads. See issue #411.
    # NAOT-LLVM: install the wasmtime of wasmtime-threads-version.txt, which still has wasi-threads, for threaded WASI.
    [switch]$Threads
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

. $PSScriptRoot/ci-variables.ps1

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Set-Location $InstallDir

# Use the same wasmtime version as the rest of the repository.
$UsePreRelease = $false
$WasmtimeVersion = $UsePreRelease ? "dev" : "v$(Get-RepoToolVersion "src/mono/wasi/wasmtime-version.txt")"
if ($Threads)
{
    # wasmtime 47 removed wasi-threads, so the pin of the repository may move past what threaded WASI can run on.
    $WasmtimeVersion = "v$(Get-RepoToolVersion "eng/pipelines/runtimelab/wasmtime-threads-version.txt")"
}

$WasmtimeHostOS = $IsWindows ? "windows" : ($IsMacOS ? "macos" : "linux")
$WasmtimeBaseName = "wasmtime-$WasmtimeVersion-$(Get-HostArchName "x86_64" "aarch64")-$WasmtimeHostOS"
$WasmtimeArchive = $IsWindows ? "$WasmtimeBaseName.zip" : "$WasmtimeBaseName.tar.xz"

if ($UsePreRelease)
{
    Write-Warning "Using the unpinned pre-release wasmtime build."
}
Save-VerifiedDownload -Uri https://github.com/bytecodealliance/wasmtime/releases/download/$WasmtimeVersion/$WasmtimeArchive -OutFile $WasmtimeArchive -NoVerify:$UsePreRelease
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
