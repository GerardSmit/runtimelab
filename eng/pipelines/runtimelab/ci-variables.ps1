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

# The version of the WASI SDK with this major version ("33.0"), one of the two that the repository uses.
function Get-WasiSdkVersion([string]$Major)
{
    $Version = @("eng/wasm/wasi-sdk-version.txt", "eng/pipelines/runtimelab/wasi-sdk-p3-version.txt" | ForEach-Object { Get-RepoToolVersion $_ } | Where-Object { $_.StartsWith("$Major.") })
    if ($Version.Count -ne 1) { throw "The repository does not use WASI SDK $Major" }
    return $Version[0]
}

# The version of its packages (create-wasi-sdk-packages.ps1): the one of the WASI SDK, and a revision for a change of the package.
function Get-WasiSdkPackageVersion([string]$Major)
{
    return "$(Get-WasiSdkVersion $Major).$((Get-ToolsConfig).wasiSdkPackageRevision)"
}

# The version of the packages with clang (create-clang-packages.ps1): the one of LLVM, and a revision for a change of the package.
function Get-ClangPackageVersion
{
    $Config = Get-ToolsConfig
    $Version = $Config.llvm.tag -replace '^llvmorg-', ''
    # NuGet leaves out a revision that is zero.
    return $Config.clangPackageRevision ? "$Version.$($Config.clangPackageRevision)" : $Version
}

# The pinned versions, commits and archive hashes of the downloaded tools (tools.json).
function Get-ToolsConfig
{
    Get-Content (Join-Path $PSScriptRoot "tools.json") -Raw | ConvertFrom-Json
}

# Downloads a file (with retries) and verifies its SHA-256 against the entry for its name in tools.json.
# -NoVerify skips the check, for downloads that cannot be pinned (e.g. a pre-release build).
function Save-VerifiedDownload([string]$Uri, [string]$OutFile, [switch]$NoVerify)
{
    # NAOT-LLVM: PowerShell 7 retries by itself; Windows PowerShell 5.1 has no such parameter and retries in a loop.
    if ($PSVersionTable.PSVersion.Major -ge 7)
    {
        Invoke-WebRequest -Uri $Uri -OutFile $OutFile -MaximumRetryCount 10 -RetryIntervalSec 10
    }
    else
    {
        $RetryCount = 10
        while ($true)
        {
            try
            {
                $RetryCount--
                Invoke-WebRequest -Uri $Uri -OutFile $OutFile
                break
            }
            catch
            {
                if ($RetryCount -le 0)
                {
                    throw "Downloading '$Uri' failed, all retries exhausted: $_"
                }
                Write-Host "Invoke-WebRequest failed with: $_"
                Start-Sleep -Seconds 10
            }
        }
    }

    if ($NoVerify)
    {
        Write-Warning "The hash of '$OutFile' is not verified."
        return
    }

    $FileName = Split-Path $OutFile -Leaf
    $Expected = (Get-ToolsConfig).sha256.$FileName
    if (!$Expected)
    {
        throw "'$FileName' has no SHA-256 in eng/pipelines/runtimelab/tools.json. Add it when adding or updating a tool version."
    }

    $Actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $OutFile).Hash
    if ($Actual -ne $Expected)
    {
        Remove-Item -LiteralPath $OutFile -Force
        throw "SHA-256 mismatch for '$FileName' downloaded from '$Uri': expected $Expected, got $Actual. If the tool version changed, update eng/pipelines/runtimelab/tools.json."
    }
}
