[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$InstallDir,
    [switch]$CI
)

# Installs wit-bindgen, which generates the C# bindings of WasmWitBindings items.
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

. $PSScriptRoot/ci-variables.ps1

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Set-Location $InstallDir

$Version = (Get-ToolsConfig)."wit-bindgen".version
$HostOS = $IsWindows ? "windows" : ($IsMacOS ? "macos" : "linux")
$BaseName = "wit-bindgen-$Version-$(Get-HostArchName "x86_64" "aarch64")-$HostOS"
$Archive = $IsWindows ? "$BaseName.zip" : "$BaseName.tar.gz"

Save-VerifiedDownload -Uri https://github.com/bytecodealliance/wit-bindgen/releases/download/v$Version/$Archive -OutFile $Archive
if ($IsWindows)
{
    Expand-Archive -LiteralPath $Archive -DestinationPath .
}
else
{
    tar -xf $Archive
}

if ($CI)
{
    Set-CIVariable "WIT_BINDGEN_PATH" "$pwd/$BaseName/wit-bindgen$($IsWindows ? '.exe' : '')"
}
