# Tests which WASI SDK a build uses (Microsoft.NETCore.Native.Wasm.targets of the package), and the download of the SDK
# (Microsoft.NETCore.Native.WasiSdk.targets) without downloading a real one: the SDKs are empty directories with a
# version, and the archive is a small local one, with its own hash.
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

$BuildTasks = Join-Path $PackagePath "tools" "netstandard" "ILCompiler.Build.Tasks.dll"

$LookupProject = Join-Path $WorkDir "lookup.proj"
@"
<Project>
  <PropertyGroup>
    <_targetOS>wasi</_targetOS>
    <IlcBuildTasksPath>$BuildTasks</IlcBuildTasksPath>
    <IlcWasiSdkCacheDirectory>$(Join-Path $WorkDir "empty")</IlcWasiSdkCacheDirectory>
    <IlcWasiSdkDownload>false</IlcWasiSdkDownload>
  </PropertyGroup>
  <Import Project="$(Join-Path $PackagePath "build" "Microsoft.NETCore.Native.Wasm.targets")" />
  <Target Name="Test" DependsOnTargets="_InitializeWasiSdk">
    <Message Importance="high" Text="SDK=[`$(_WasiSdkPath)]" />
  </Target>
</Project>
"@ > $LookupProject

$Sdks = @{}
foreach ($Version in 29, 33, 35)
{
    $Sdks[$Version] = Join-Path $WorkDir "sdk-$Version"
    New-Item -ItemType Directory -Force (Join-Path $Sdks[$Version] "share" "wasi-sysroot") | Out-Null
    "$Version.0+test" > (Join-Path $Sdks[$Version] "VERSION")
}

# "$Variables" has the values of WASI_SDK_PATH, WASI_SDK_PATH_33 and WASI_SDK_PATH_35. The ones it leaves out are not set.
function Test-Lookup([string]$Case, [hashtable]$Variables, [string[]]$Properties, [string]$Expected, [bool]$Succeeds = $true)
{
    $Names = "WASI_SDK_PATH", "WASI_SDK_PATH_33", "WASI_SDK_PATH_35"
    $Saved = @{}
    foreach ($Variable in $Names)
    {
        $Saved[$Variable] = [Environment]::GetEnvironmentVariable($Variable)
        [Environment]::SetEnvironmentVariable($Variable, $Variables[$Variable])
    }
    try
    {
        $Output = & $Dotnet msbuild $LookupProject -nologo -t:Test @Properties 2>&1 | Out-String
        $Succeeded = $LastExitCode -eq 0
    }
    finally
    {
        foreach ($Variable in $Names) { [Environment]::SetEnvironmentVariable($Variable, $Saved[$Variable]) }
    }
    if ($Succeeded -ne $Succeeds -or !$Output.Contains($Expected))
    {
        Write-Host $Output
        throw "WASI SDK lookup, ${Case}: expected the build to $($Succeeds ? 'succeed' : 'fail') with '$Expected'"
    }
    Write-Host "WASI SDK lookup, ${Case}: passed"
}

$Both = @{ WASI_SDK_PATH = $Sdks[33]; WASI_SDK_PATH_35 = $Sdks[35] }
Test-Lookup "preview 2" $Both "-p:WasiVersion=p2" "SDK=[$($Sdks[33])]"
Test-Lookup "preview 3" $Both "-p:WasiVersion=p3" "SDK=[$($Sdks[35])]"
Test-Lookup "preview 2 with 35" $Both "-p:WasiVersion=p2", "-p:IlcWasiSdkVersion=35" "SDK=[$($Sdks[35])]"
Test-Lookup "preview 3 with 33" $Both "-p:WasiVersion=p3", "-p:IlcWasiSdkVersion=33" "SDK=[$($Sdks[33])]"
Test-Lookup "path property" $Both "-p:WasiVersion=p2", "-p:IlcWasiSdkPath=$($Sdks[35])" "SDK=[$($Sdks[35])]"
Test-Lookup "untested version" @{ WASI_SDK_PATH = $Sdks[29] } "-p:WasiVersion=p2" "Wasi SDK version 29.0 is being used"
Test-Lookup "preview 3 without 35" @{ WASI_SDK_PATH = $Sdks[33] } "-p:WasiVersion=p3" "WASI SDK 35 not found" $false
Test-Lookup "no SDK" @{} "-p:WasiVersion=p2" "WASI SDK 33 not found" $false
Test-Lookup "path property with another version" @{} "-p:WasiVersion=p2", "-p:IlcWasiSdkVersion=35", "-p:IlcWasiSdkPath=$($Sdks[33])" "IlcWasiSdkVersion is 35, but" $false
Test-Lookup "variable with another version" @{ WASI_SDK_PATH_35 = $Sdks[33] } "-p:WasiVersion=p3" "but the SDK there is version 33.0" $false
Test-Lookup "directory without an SDK" @{ WASI_SDK_PATH = $WorkDir } "-p:WasiVersion=p2" "is not a WASI SDK" $false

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
    <IlcBuildTasksPath>$BuildTasks</IlcBuildTasksPath>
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
