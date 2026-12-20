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

# Provision Emscripten the way the rest of the repository does: from the emsdk and Node.js packages whose
# versions eng/Version.Details.xml tracks, composed into the shared wasm tool cache (eng/wasm/WasmToolCache.props).
$RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
$BuildScript = $IsWindows ? (Join-Path $RepoRoot "build.cmd") : (Join-Path $RepoRoot "build.sh")
$env:DOTNET_WASM_TOOL_CACHE_DIR = $InstallDir
# An existing EMSDK would be used instead of provisioning one (eng/AcquireEmscriptenSdk.targets).
Remove-Item Env:EMSDK -ErrorAction SilentlyContinue
& $BuildScript -subset provision.emsdk -os browser
if ($LastExitCode -ne 0) { Write-Error "Provisioning Emscripten $EmscriptenVersion failed" }

$Emsdk = Get-ChildItem (Join-Path $InstallDir "emscripten") -Directory -Filter "$EmscriptenVersion-*" -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -notlike "*.tmp-*" -and (Test-Path "$($_.FullName).complete") } |
    Select-Object -First 1 -ExpandProperty FullName
if (!$Emsdk) { Write-Error "Emscripten $EmscriptenVersion not found in '$InstallDir/emscripten'" }

if ($CI)
{
    Set-CIVariable "EMSDK" $Emsdk

    $BundledPython = Join-Path $Emsdk "python" "python.exe"
    if (!$env:EMSDK_PYTHON -and (Test-Path $BundledPython))
    {
        # The Python that comes with the Windows packages, as "emsdk_env.cmd" would set it up.
        Set-CIVariable "EMSDK_PYTHON" $BundledPython
    }
    elseif ($env:EMSDK_PYTHON)
    {
        # Workaround for https://github.com/dotnet/runtime/issues/116746
        Set-CIVariable "EMSDK_PYTHON" $env:EMSDK_PYTHON
    }
}
