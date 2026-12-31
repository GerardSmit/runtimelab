# Prints "true" or "false": whether a feed has a version of a package, and saves it if asked. A job uses it to make only what
# is missing.
[CmdletBinding(PositionalBinding=$false)]
param(
    [Parameter(Mandatory)][string]$Id,
    [Parameter(Mandatory)][string]$Version,
    # GitHub Packages needs the token in NUGET_AUTH_TOKEN.
    [Parameter(Mandatory)][ValidateSet("nuget.org", "github")][string]$Feed,
    # The directory to save the package in.
    [string]$SaveTo = ""
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$Name = $Id.ToLowerInvariant()
$Request = @{ Uri = "https://api.nuget.org/v3-flatcontainer/$Name/index.json"; Headers = @{} }
if ($Feed -eq "github")
{
    $Owner = $env:GITHUB_REPOSITORY_OWNER ? $env:GITHUB_REPOSITORY_OWNER : "GerardSmit"
    $Token = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${Owner}:$env:NUGET_AUTH_TOKEN"))
    $Request = @{ Uri = "https://nuget.pkg.github.com/$Owner/download/$Name/index.json"; Headers = @{ Authorization = "Basic $Token" } }
}
$Response = Invoke-WebRequest @Request -SkipHttpErrorCheck -MaximumRetryCount 5 -RetryIntervalSec 5
if ($Response.StatusCode -eq 404) { "false"; exit 0 }
if ($Response.StatusCode -ne 200) { throw "$($Request.Uri) answered with status $($Response.StatusCode)" }
# The content is bytes when the server does not say that it is text.
$Content = $Response.Content -is [byte[]] ? [Text.Encoding]::UTF8.GetString($Response.Content) : $Response.Content
$Exists = ($Content | ConvertFrom-Json).versions -contains $Version.ToLowerInvariant()
if ($Exists -and $SaveTo)
{
    $Request.Uri = $Request.Uri.Replace("index.json", "$($Version.ToLowerInvariant())/$Name.$($Version.ToLowerInvariant()).nupkg")
    Invoke-WebRequest @Request -OutFile (Join-Path $SaveTo "$Id.$Version.nupkg") -MaximumRetryCount 5 -RetryIntervalSec 5
    Write-Host "Downloaded $Id $Version from $Feed"
}
$Exists ? "true" : "false"
