param(
    $InstallDir,
    [switch]$CI,
    # WASI SDK 35, next to the one that the repository pins: its directory is named by WASI_SDK_PATH_35.
    [switch]$Preview3
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
. $PSScriptRoot/ci-variables.ps1

# Use the same WASI SDK version as the rest of the repository ("<major>.<minor>").
$VersionFile = $Preview3 ? "eng/pipelines/runtimelab/wasi-sdk-p3-version.txt" : "eng/wasm/wasi-sdk-version.txt"
$WasiSdkFullVersion = Get-RepoToolVersion $VersionFile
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
$DirName = $Preview3 ? "wasi-sdk-$WasiSdkVersion" : "wasi-sdk"
mv $WasiSdkDirName $DirName

if ($CI)
{
    $Variable = $Preview3 ? "WASI_SDK_PATH_$WasiSdkVersion" : "WASI_SDK_PATH"
    Set-CIVariable $Variable "$InstallDir/$DirName"
    # CI installs the SDKs that it tests with: a missing one is an error, and not a download by the build.
    Set-CIVariable "IlcWasiSdkDownload" "false"
}
