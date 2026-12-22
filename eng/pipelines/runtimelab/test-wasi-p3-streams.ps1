# Joins the two components of smoke-test-wasi-p3-streams, and runs the result in wasmtime.
[CmdletBinding(PositionalBinding=$false)]
param(
    [Parameter(Mandatory)][string]$Client,
    [Parameter(Mandatory)][string]$Peer,
    [Parameter(Mandatory)][string]$Output,
    [string]$Wasmtime = "wasmtime",
    [string]$Node = "node"
)
$ErrorActionPreference = "Stop"

& $Node (Join-Path $PSScriptRoot "smoke-test-wasi-p3-streams" "compose.mjs") $Client $Peer "test:streams/peer" $Output
if ($LastExitCode -ne 0) { throw "The components could not be joined" }

$Lines = & $Wasmtime run -W timeout=120s $Output 2>&1 | ForEach-Object { "$_" }
$ExitCode = $LastExitCode
$Lines | Write-Host
if ($ExitCode -ne 100 -or $Lines -notcontains "PASSED") { throw "The test failed (exit code $ExitCode)" }

# Each component reports the failure of the stream that it passed on.
foreach ($Side in "client", "peer")
{
    if (!($Lines -match "InvalidOperationException: The source of the $Side is broken")) { throw "The exception of the $Side is lost" }
}
