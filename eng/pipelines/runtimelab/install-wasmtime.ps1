[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$InstallDir,
    [switch]$CI,
    # TODO-LLVM: pins wasmtime for wasi-threads; remove once the current wasmtime supports WASI threads. See issue #411.
    # NAOT-LLVM: install the wasmtime of wasmtime-threads-version.txt, which still has wasi-threads, for threaded WASI.
    [switch]$Threads,
    # NAOT-LLVM: install the wasmtime of wasmtime-p3-version.txt next to the other one, for WASI preview 3, and name it in WASMTIME_P3.
    [switch]$Preview3,
    # NAOT-LLVM: like -Preview3, with the version of wasmtime-p3-threads-version.txt, which has the cooperative threads of the component model.
    [switch]$Preview3Threads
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
if ($Preview3)
{
    # Preview 3 is on by default since wasmtime 46, which the pin of the repository has not reached. 48, a long-term support
    # release, is the first one that keeps running when a call outlives the async export that started it.
    $WasmtimeVersion = "v$(Get-RepoToolVersion "eng/pipelines/runtimelab/wasmtime-p3-version.txt")"
}
if ($Preview3Threads)
{
    $WasmtimeVersion = "v$(Get-RepoToolVersion "eng/pipelines/runtimelab/wasmtime-p3-threads-version.txt")"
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

if ($CI -and ($Preview3 -or $Preview3Threads))
{
    Set-CIVariable "WASMTIME_P3" "$pwd/$WasmtimeBaseName/wasmtime$($IsWindows ? '.exe' : '')"
}
elseif ($CI)
{
    Add-CIPath "$pwd/$WasmtimeBaseName"
}
