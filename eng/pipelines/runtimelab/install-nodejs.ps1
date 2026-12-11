$InstallPath = $Args[0]
. $PSScriptRoot/ci-variables.ps1
$NodeJSVersion = "v20.2.0"

$HostArch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
if ($IsWindows)
{
    $NodeJSInstallName = "node-$NodeJSVersion-win-$HostArch"
    $NodeJSZipName = "$NodeJSInstallName.zip"
}
else
{
    $NodeJSHostOS = $IsMacOS ? "darwin" : "linux"
    $NodeJSInstallName = "node-$NodeJSVersion-$NodeJSHostOS-$HostArch"
    $NodeJSZipName = "$NodeJSInstallName.tar.xz"
}

if (!(Test-Path $InstallPath))
{
    mkdir $InstallPath
}

$RetryCount = 10
$RetryInterval = 10

while ($RetryCount -gt 0)
{
    try
    {
        $RetryCount--
        Invoke-WebRequest -Uri "https://nodejs.org/dist/$NodeJSVersion/$NodeJSZipName" -OutFile "$InstallPath\$NodeJSZipName"
        break
    }
    catch [System.Net.WebException]
    {
        Write-Host "Invoke-WebRequest failed with: $_"
        Write-Host "Retrying in $RetryInterval seconds; $RetryCount retries remaining"
        Start-Sleep -Seconds $RetryInterval
    }
}

if ($RetryCount -le 0)
{
    Write-Host "All retries exhausted; exiting with error"
    exit 1
}

if ($IsWindows)
{
    Expand-Archive -LiteralPath "$InstallPath\$NodeJSZipName" -DestinationPath $InstallPath -Force
    $NodeJSExePath = "$InstallPath\$NodeJSInstallName\node.exe"
    $NpmExePath = "$InstallPath\$NodeJSInstallName\npm.cmd"
}
else
{
    tar xJf $InstallPath/$NodeJSZipName -C $InstallPath
    $NodeJSExePath = "$InstallPath/$NodeJSInstallName/bin/node"
    $NpmExePath = "$InstallPath/$NodeJSInstallName/bin/npm"
}

if (!(Test-Path $NodeJSExePath))
{
    Write-Error "Did not find NodeJS at: '$NodeJSExePath'"
    exit 1
}

if (!(Test-Path $NpmExePath))
{
    Write-Error "Did not find NPM at: '$NpmExePath'"
    exit 1
}

Set-CIVariable "NODEJS_EXECUTABLE" $NodeJSExePath
Set-CIVariable "NPM_EXECUTABLE" $NpmExePath
