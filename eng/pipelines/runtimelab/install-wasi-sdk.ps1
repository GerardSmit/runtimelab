param(
    $InstallDir,
    [switch]$CI
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
. $PSScriptRoot/ci-variables.ps1

# Use the same WASI SDK version as the rest of the repository ("<major>.<minor>").
$WasiSdkFullVersion = Get-RepoToolVersion "eng/wasm/wasi-sdk-version.txt"
$WasiSdkVersion = $WasiSdkFullVersion.Split(".")[0]

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$InstallDir = (Resolve-Path $InstallDir).Path
Set-Location -Path $InstallDir

$WasiSdkHostOS = $IsWindows ? "windows" : ($IsMacOS ? "macos" : "linux")
$WasiSdkHost = "$(Get-HostArchName "x86_64" "arm64")-$WasiSdkHostOS"
$WasiSdkDirName = "wasi-sdk-$WasiSdkFullVersion-$WasiSdkHost"
$WasiSdkGzFile = "$WasiSdkDirName.tar.gz"

Save-VerifiedDownload -Uri https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$WasiSdkVersion/$WasiSdkGzFile -OutFile $WasiSdkGzFile

tar -xzf $WasiSdkGzFile
mv $WasiSdkDirName wasi-sdk

if ($CI)
{
    Set-CIVariable "WASI_SDK_PATH" "$InstallDir/wasi-sdk"
}
