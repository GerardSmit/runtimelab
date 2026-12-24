# Tests the download of the WASI SDK (Microsoft.NETCore.Native.WasiSdk.targets of the package) without downloading a
# real one: the archive is a small local one, with its own hash.
param(
    # The directory of the package Microsoft.DotNet.ILCompiler.LLVM, with "build" and "tools".
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$WorkDir,
    [string]$Dotnet = "dotnet"
)
$ErrorActionPreference = "Stop"

if (Test-Path $WorkDir)
{
    Remove-Item -Recurse -Force $WorkDir
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path

$Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq "Arm64" ? "arm64" : "x86_64"
$System = $IsWindows ? "windows" : ($IsMacOS ? "macos" : "linux")
$Name = "wasi-sdk-33.0-$Architecture-$System"
$Tar = $IsWindows ? (Join-Path $env:SystemRoot "System32" "tar.exe") : "tar"

New-Item -ItemType Directory -Force (Join-Path $WorkDir "source" $Name) | Out-Null
"33.0+test" > (Join-Path $WorkDir "source" $Name "VERSION")
$Archive = Join-Path $WorkDir "$Name.tar.gz"
& $Tar -czf $Archive -C (Join-Path $WorkDir "source") $Name
if ($LastExitCode -ne 0) { throw "Creating the archive failed" }
$Sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $Archive).Hash

$Project = Join-Path $WorkDir "download.proj"
@"
<Project>
  <PropertyGroup>
    <_targetOS>wasi</_targetOS>
    <_WasiSdkNeededVersion>33</_WasiSdkNeededVersion>
    <IlcBuildTasksPath>$(Join-Path $PackagePath "tools" "netstandard" "ILCompiler.Build.Tasks.dll")</IlcBuildTasksPath>
  </PropertyGroup>
  <Import Project="$(Join-Path $PackagePath "build" "Microsoft.NETCore.Native.WasiSdk.targets")" />
  <ItemGroup>
    <_IlcWasiSdkArchive Remove="@(_IlcWasiSdkArchive)" />
    <_IlcWasiSdkArchive Include="$Name.tar.gz" Url="`$(TestUrl)" Sha256="`$(TestSha256)" Size="1048576" />
  </ItemGroup>
  <Target Name="Test" DependsOnTargets="_DownloadWasiSdk">
    <Message Importance="high" Text="SDK=[`$(_WasiSdkPath)]" />
  </Target>
</Project>
"@ > $Project

function Get-Arguments([string]$Cache, [string]$Url = $Archive, [string]$Hash = $Sha256, [string]$Download = "true", [string]$Stall = "60")
{
    "msbuild", $Project, "-nologo", "-t:Test", "-p:IlcWasiSdkCacheDirectory=$(Join-Path $WorkDir $Cache)",
        "-p:TestUrl=$Url", "-p:TestSha256=$Hash", "-p:IlcWasiSdkDownload=$Download", "-p:_IlcWasiSdkStallTimeoutSeconds=$Stall"
}

function Invoke-Download([string]$Case, [bool]$Succeeds, [string]$Expected, [hashtable]$Parameters)
{
    $Arguments = Get-Arguments @Parameters
    $Output = & $Dotnet @Arguments 2>&1 | Out-String
    if (($LastExitCode -eq 0) -ne $Succeeds -or !$Output.Contains($Expected))
    {
        Write-Host $Output
        throw "WASI SDK download, ${Case}: expected the build to $($Succeeds ? 'succeed' : 'fail') with '$Expected'"
    }
    Write-Host "WASI SDK download, ${Case}: passed"
}

$Sdk = Join-Path $WorkDir "cache" $Name
Invoke-Download "download turned off" $true "SDK=[]" @{ Cache = "cache"; Download = "false" }
Invoke-Download "wrong hash" $false "and not the expected" @{ Cache = "cache"; Hash = "0" * 64 }
if ((Test-Path $Sdk) -or (Get-ChildItem (Join-Path $WorkDir "cache") -Directory)) { throw "An archive with a wrong hash left files in the cache" }
Invoke-Download "cut off archive" $false "failed" @{ Cache = "cache"; Url = $Project }
Invoke-Download "download" $true "SDK=[$Sdk]" @{ Cache = "cache" }
if (!(Test-Path (Join-Path $Sdk "VERSION"))) { throw "The downloaded SDK has no VERSION file" }
Invoke-Download "from the cache" $true "SDK=[$Sdk]" @{ Cache = "cache"; Url = "missing"; Download = "false" }

# A cache which can't be written fails the build, and does not wait for it.
New-Item -ItemType Directory -Force (Join-Path $WorkDir "unusable" "$Name.lock") | Out-Null
Invoke-Download "unusable cache" $false "failed" @{ Cache = "unusable" }

# A server which stops in the middle of the archive: each attempt ends after the stall timeout.
$Listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$Listener.Start()
$Server = Start-ThreadJob -ScriptBlock {
    param($Listener)
    $Clients = @()
    while ($true)
    {
        $Client = $Listener.AcceptTcpClient()
        $Clients += $Client
        $Stream = $Client.GetStream()
        $null = $Stream.Read([byte[]]::new(4096), 0, 4096)
        $Response = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: 1000`r`n`r`npartial")
        $Stream.Write($Response, 0, $Response.Length)
    }
} -ArgumentList $Listener
try
{
    Invoke-Download "stalled download" $false "got no data for 2 seconds" @{ Cache = "stalled"; Url = "http://127.0.0.1:$($Listener.LocalEndpoint.Port)/sdk"; Stall = "2" }
}
finally
{
    $Listener.Stop()
    Remove-Job $Server -Force
}

# Builds which run at the same time.
$Jobs = 1..3 | ForEach-Object {
    $Arguments = Get-Arguments "parallel"
    Start-Job -ScriptBlock { param($Dotnet, $Arguments) & $Dotnet @Arguments 2>&1 | Out-String; "EXIT=$LastExitCode" } -ArgumentList $Dotnet, $Arguments
}
$Expected = "SDK=[$(Join-Path $WorkDir "parallel" $Name)]"
# Not with "-AutoRemoveJob": it sometimes finds the job gone already, which fails the test after the builds passed.
foreach ($Output in $Jobs | ForEach-Object { Receive-Job $_ -Wait | Out-String })
{
    if (!$Output.Contains("EXIT=0") -or !$Output.Contains($Expected))
    {
        Write-Host $Output
        throw "WASI SDK download, parallel builds: failed"
    }
}
Remove-Job $Jobs -Force
Write-Host "WASI SDK download, parallel builds: passed"
