param(
    $InstallDir,
    [switch]$CI
)

$ErrorActionPreference="Stop"
. $PSScriptRoot/ci-variables.ps1

# Use the same Emscripten version as the rest of the repository (and the .NET SDK's workload).
$EmscriptenVersion = Get-RepoToolVersion "src/mono/browser/emscripten-version.txt"

New-Item -ItemType Directory -Force -Path $InstallDir
$InstallDir = (Resolve-Path $InstallDir).Path

Set-Location -Path $InstallDir

if (!(Test-Path emsdk))
{
    git clone --depth 1 https://github.com/emscripten-core/emsdk.git
    if ($LastExitCode -ne 0) { Write-Error "Cloning emsdk failed" }
}

Set-Location -Path emsdk

./emsdk install $EmscriptenVersion
if ($LastExitCode -ne 0) { Write-Error "emsdk install $EmscriptenVersion failed" }
./emsdk activate $EmscriptenVersion
if ($LastExitCode -ne 0) { Write-Error "emsdk activate $EmscriptenVersion failed" }

if ($CI)
{
    Set-CIVariable "EMSDK" "$InstallDir/emsdk"

    if ($env:EMSDK_PYTHON)
    {
        # Workaround for https://github.com/dotnet/runtime/issues/116746
        Set-CIVariable "EMSDK_PYTHON" $env:EMSDK_PYTHON
    }
}

