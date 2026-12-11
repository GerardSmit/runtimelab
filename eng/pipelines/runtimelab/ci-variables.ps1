# Helpers for exporting variables from the install scripts to the hosting CI system.
# Both Azure Pipelines ("##vso" logging commands) and GitHub Actions (GITHUB_ENV / GITHUB_PATH) are supported.

function Set-CIVariable([string]$Name, [string]$Value)
{
    Write-Host "Setting $Name to '$Value'"
    [Environment]::SetEnvironmentVariable($Name, $Value, "Process")

    if ($env:GITHUB_ENV)
    {
        Add-Content -Path $env:GITHUB_ENV -Value "$Name=$Value" -Encoding utf8
    }
    else
    {
        Write-Host "##vso[task.setvariable variable=$Name]$Value"
    }
}

function Add-CIPath([string]$Path)
{
    Write-Host "Adding to PATH: '$Path'"
    $env:PATH = "$Path$([IO.Path]::PathSeparator)$env:PATH"

    if ($env:GITHUB_PATH)
    {
        Add-Content -Path $env:GITHUB_PATH -Value $Path -Encoding utf8
    }
    else
    {
        Write-Host "##vso[task.prependpath]$Path"
    }
}

# The "<arch>" of the machine, as the WebAssembly tools name it in their downloads.
function Get-HostArchName([string]$X64Name, [string]$Arm64Name)
{
    $HostArch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    switch ($HostArch)
    {
        "X64" { return $X64Name }
        "Arm64" { return $Arm64Name }
        default { throw "Unsupported host architecture: $HostArch" }
    }
}

# The versions of the WebAssembly tools are shared with the rest of the repository (and so with
# what the .NET SDK of the same version uses): each one lives in a single-line text file.
function Get-RepoToolVersion([string]$RelativePath)
{
    $RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
    (Get-Content (Join-Path $RepoRoot $RelativePath) -TotalCount 1).Trim()
}
