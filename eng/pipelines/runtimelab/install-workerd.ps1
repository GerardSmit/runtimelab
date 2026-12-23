# Installs workerd, the runtime of Cloudflare Workers, for the Workers smoke tests of test-packages.ps1, and names it
# in WORKERD. Fails when there is no workerd that runs afterwards.
[CmdletBinding(PositionalBinding=$false)]
param([Parameter(Mandatory)][string]$InstallDir)

$ErrorActionPreference = "Stop"
. $PSScriptRoot/ci-variables.ps1

# The version of the Wrangler that the generated configuration is tested with.
$WorkerdVersion = "1.20261208.1"

# The Emscripten packages for Unix have an npm that is not executable, and their directory comes first on the path.
# PowerShell opens such a file with the desktop's program for it, which neither fails nor sets an exit code.
$Npm = Get-Command npm -CommandType Application -All |
    Where-Object { $IsWindows -or ([IO.File]::GetUnixFileMode($_.Source) -band [IO.UnixFileMode]::UserExecute) } |
    Select-Object -First 1 -ExpandProperty Source
if (!$Npm) { throw "No npm on the path that can be run" }

Write-Host "Installing workerd $WorkerdVersion with '$Npm'"
$global:LastExitCode = $null
& $Npm install --no-save --prefix $InstallDir "workerd@$WorkerdVersion"
if ($LastExitCode -ne 0) { throw "Installing workerd failed (exit code '$LastExitCode')" }

$Platform = "$($IsWindows ? 'windows' : ($IsMacOS ? 'darwin' : 'linux'))-$(Get-HostArchName '64' 'arm64')"
$Workerd = Join-Path $InstallDir "node_modules" "@cloudflare" "workerd-$Platform" "bin" "workerd$($IsWindows ? '.exe' : '')"
if (!(Test-Path $Workerd)) { throw "workerd not found at '$Workerd'" }
$global:LastExitCode = $null
& $Workerd --version
if ($LastExitCode -ne 0) { throw "'$Workerd' does not run (exit code '$LastExitCode')" }

Set-CIVariable "WORKERD" $Workerd
