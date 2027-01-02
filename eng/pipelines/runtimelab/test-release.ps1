# Checks a release from nuget.org as a new user: makes projects with "dotnet new", adds the MSBuild SDK, and publishes and runs
# each one. The NuGet cache is empty, nuget.org is the only source, and the installed Emscripten, WASI SDK and clang are hidden.
# It downloads more than 1 GB.
#
#   ./test-release.ps1 -Version 11.0.1-llvm.6
#
# It needs the .NET 11 SDK, Node.js, wasmtime (a second one for WASI preview 3) and Chrome, and what a native app needs on this
# machine (docs/using-nativeaot/native-targets.md), and on Windows LLVM for the Windows CE case. Docker with Linux containers runs
# the applications that are published for another Linux; without it, or where it cannot run an architecture, the check only looks
# at the file. Another machine without these tools is a better check of the prerequisites.
[CmdletBinding(PositionalBinding=$false)]
param(
    [Parameter(Mandatory)][string]$Version,
    # Directories with packages, to try the script before a release. The packages that they don't have come from nuget.org.
    [string[]]$PackagesPath = @(),
    # Only the cases whose name matches this regular expression.
    [string]$Case = "",
    [string]$Dotnet = "dotnet",
    [string]$Node = ($env:NODEJS_EXECUTABLE ? $env:NODEJS_EXECUTABLE : "node"),
    # wasmtime 47 or later runs preview 3 without a flag.
    [string]$Wasmtime = "wasmtime",
    [string]$WasmtimeP3 = ($env:WASMTIME_P3 ? $env:WASMTIME_P3 : "wasmtime"),
    [string]$Chrome = $env:CHROME_PATH,
    [string]$Docker = "docker",
    # The image that runs the applications for Linux: what a .NET application needs, without .NET.
    [string]$LinuxImage = "mcr.microsoft.com/dotnet/runtime-deps:11.0",
    # A new directory, outside of the repository, so that its build files are not used.
    [string]$WorkPath = (Join-Path ([IO.Path]::GetTempPath()) "naot-release-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"),
    # Keeps the projects and the packages when all cases pass.
    [switch]$Keep
)
$ErrorActionPreference = "Stop"

$Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$NativeRid = "$($IsWindows ? 'win' : $IsMacOS ? 'osx' : 'linux')-$Architecture"

if (Test-Path $WorkPath) { throw "'$WorkPath' exists: the check needs a new directory" }
New-Item -ItemType Directory $WorkPath | Out-Null
$WorkPath = (Resolve-Path $WorkPath).Path

# The tools that run the applications, found before the others are hidden.
foreach ($Tool in "Dotnet", "Node", "Wasmtime", "WasmtimeP3")
{
    Set-Variable $Tool (Get-Command (Get-Variable $Tool -ValueOnly) -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
}
if (!$Chrome)
{
    $Candidates = $IsWindows ? @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:LOCALAPPDATA | Where-Object { $_ } | ForEach-Object { Join-Path $_ "Google/Chrome/Application/chrome.exe" }) :
        @("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome") + @(Get-Command "google-chrome", "chromium", "chromium-browser" -ErrorAction SilentlyContinue | ForEach-Object Source)
    $Chrome = $Candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (!$Chrome) { throw "Chrome not found, set -Chrome" }
}
$Docker = Get-Command $Docker -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if ($Docker -and "$(& $Docker version --format '{{.Server.Os}}' 2>$null)" -ne "linux") { $Docker = "" }

$SavedVariables = @{}
function Set-CheckVariable([string]$Name, [string]$Value)
{
    if (!$SavedVariables.ContainsKey($Name)) { $SavedVariables[$Name] = [Environment]::GetEnvironmentVariable($Name) }
    [Environment]::SetEnvironmentVariable($Name, $Value ? $Value : $null)
}

function Hide-InstalledTools
{
    foreach ($Name in "EMSDK", "EMSDK_NODE", "EMSDK_PYTHON", "EM_CONFIG", "EmscriptenSdkToolsPath", "WASI_SDK_PATH", "WASI_SDK_PATH_33", "WASI_SDK_PATH_35", "IlcWasiSdkDownload", "IlcEmscriptenDownload")
    {
        Set-CheckVariable $Name $null
    }
    $Extension = $IsWindows ? ".exe" : ""
    $Hidden = "clang", "lld-link", "wasm-ld", "emcc"
    $Path = $env:PATH.Split([IO.Path]::PathSeparator) | Where-Object {
        $Directory = $_
        # On other systems, clang can be in the directory of all programs. The packages have to win there.
        $_ -and (!$IsWindows -or !($Hidden | Where-Object { Test-Path (Join-Path $Directory "$_$Extension") }))
    }
    # run.mjs of the web app starts "wasmtime".
    Set-CheckVariable "PATH" ((@(Split-Path $Wasmtime) + $Path) -join [IO.Path]::PathSeparator)
    if ($IsWindows)
    {
        # The build looks for clang in "LLVM" there. Windows gives a new process the value of the second one. Visual Studio is
        # found through "ProgramFiles(x86)".
        Set-CheckVariable "ProgramFiles" (Join-Path $WorkPath "no-program-files")
        Set-CheckVariable "ProgramW6432" (Join-Path $WorkPath "no-program-files")
    }

    Set-CheckVariable "NUGET_PACKAGES" (Join-Path $WorkPath "packages")
    Set-CheckVariable "NUGET_HTTP_CACHE_PATH" (Join-Path $WorkPath "http-cache")
    Set-CheckVariable "DOTNET_NOLOGO" "1"
    # Build processes that stay keep the packages open.
    Set-CheckVariable "MSBUILDDISABLENODEREUSE" "1"
    Set-CheckVariable "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER" "1"
    if ([IO.Path]::GetFileNameWithoutExtension($Dotnet) -eq "dotnet") { Set-CheckVariable "DOTNET_ROOT" (Split-Path $Dotnet) }
}

$Sources = @($PackagesPath | ForEach-Object { "    <add key=`"local$($PackagesPath.IndexOf($_))`" value=`"$((Resolve-Path $_).Path)`" />" }) -join "`n"
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
$Sources
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <fallbackPackageFolders>
    <clear />
  </fallbackPackageFolders>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@ | Set-Content (Join-Path $WorkPath "NuGet.config")

function Invoke-Tool([string]$Program, [string[]]$Arguments)
{
    $Output = @(& $Program @Arguments 2>&1 | ForEach-Object { "$_" })
    $Output | Write-Host
    if ($LastExitCode -ne 0)
    {
        # The first error says more, such as the package that a release does not have.
        $FirstError = "$($Output -match '\berror [A-Z]+\d+:' | Select-Object -First 1)" -replace '^.*?\berror ', ': '
        throw "'$(Split-Path $Program -Leaf) $Arguments' failed with exit code $LastExitCode$FirstError"
    }
    return $Output
}

# Makes a project from a template, with the MSBuild SDK in place of the one of .NET or added to it.
function New-Project([string]$Template, [string]$Name, [string]$Directory, [switch]$Added)
{
    Invoke-Tool $Dotnet @("new", $Template, "-n", $Name, "-o", $Directory) | Out-Null
    $Project = Join-Path $Directory "$Name.csproj"
    $Text = Get-Content -Raw $Project
    $New = $Added ? ($Text -replace '(<Project Sdk="[^"]*">)', "`$1`n  <Sdk Name=`"GerardSmit.NativeAOT.LLVM`" Version=`"$Version`" />") :
        ($Text -replace '<Project Sdk="Microsoft\.NET\.Sdk">', "<Project Sdk=`"GerardSmit.NativeAOT.LLVM/$Version`">")
    if ($New -ceq $Text) { throw "Cannot add the MSBuild SDK to the template '$Template'" }
    Set-Content -NoNewline -LiteralPath $Project -Value $New
}

# Returns the publish directory.
function Publish-Project([string]$Directory, [string]$Rid, [string[]]$Arguments)
{
    Push-Location $Directory
    try
    {
        $RidArguments = $Rid ? @("-r", $Rid) : @()
        Invoke-Tool $Dotnet (@("publish") + $RidArguments + $Arguments) | Out-Null
    }
    finally { Pop-Location }
    $Path = Join-Path $Directory "bin" "Release" "net11.0"
    return $Rid ? (Join-Path $Path $Rid "publish") : (Join-Path $Path "publish")
}

function Assert-Output([string[]]$Output, [string]$Expected)
{
    if (!($Output -match [regex]::Escape($Expected))) { throw "The output does not have '$Expected'" }
}

function Assert-WebApp([string]$Directory, [string]$Rid, [string]$Expected, [string]$Path = "/", [string]$ExpectedLog = "")
{
    # It ends with exit code 100 when it passes.
    $Output = & $Node (Join-Path $PSScriptRoot "smoke-test-sdk-web" "run.mjs") $Directory $Rid $Expected $Path 2>&1 | ForEach-Object { "$_" }
    $Output | Write-Host
    Assert-Output $Output "PASSED"
    if ($ExpectedLog) { Assert-Output $Output $ExpectedLog }
}

# The compiler of the .NET SDK makes a working application too.
function Assert-CompiledWithLlvm([string]$Directory)
{
    if (!(Get-ChildItem (Join-Path $Directory "obj") -Recurse -Filter "App.data.bc")) { throw "The application is not compiled with LLVM" }
}

# Publishes a console app for another Linux, checks the ELF header and runs it in Docker, when that can.
function Assert-CrossPublishedApp([string]$Directory, [string]$Rid)
{
    # The number of bits, the number of the machine, and the platform of Docker. There is no image for ARMv6; ARMv7 runs its code.
    $Bits, $Machine, $Platform = @{
        "linux-x64" = 64, 62, "linux/amd64"
        "linux-arm64" = 64, 183, "linux/arm64"
        "linux-arm" = 32, 40, "linux/arm/v7"
        "linux-armv6" = 32, 40, "linux/arm/v7"
    }[$Rid]

    New-Project "console" "App" $Directory
    $Publish = Publish-Project $Directory $Rid
    Assert-CompiledWithLlvm $Directory
    # The start of an ELF file: the class (1 is 32 bits, 2 is 64), little endian, and at 18 the number of the machine.
    $Header = Get-Content (Join-Path $Publish "App") -AsByteStream -TotalCount 20
    if ([BitConverter]::ToString($Header, 0, 6) -ne "7F-45-4C-46-0$($Bits / 32)-01" -or [BitConverter]::ToUInt16($Header, 18) -ne $Machine) { throw "The application is not a $Rid executable" }

    $File = "The file is a $Bits-bit ELF executable of machine $Machine."
    if (!$Docker)
    {
        $script:Note = "Not run: there is no Docker with Linux containers. $File"
        return
    }
    # A program of the image shows whether this machine runs the platform.
    $Probe = @(& $Docker run --rm --platform $Platform $LinuxImage /bin/true 2>&1 | ForEach-Object { "$_" })
    if ($LastExitCode -ne 0)
    {
        $script:Note = "Not run: Docker cannot run $Platform here ($($Probe | Select-Object -Last 1)). $File"
        return
    }
    Assert-Output (Invoke-Tool $Docker @("run", "--rm", "--platform", $Platform, "-v", "${Publish}:/app:ro", $LinuxImage, "/app/App")) "Hello, World!"
    if ($Rid -eq "linux-armv6") { $script:Note = "Ran as ARMv7: there is no ARMv6 image." }
}

$Executable = $IsWindows ? ".exe" : ""
$Cases = [ordered]@{
    "console $NativeRid" = {
        param($Directory)
        New-Project "console" "App" $Directory
        $Publish = Publish-Project $Directory $NativeRid
        Assert-CompiledWithLlvm $Directory
        Assert-Output (Invoke-Tool (Join-Path $Publish "App$Executable")) "Hello, World!"
    }
    "console browser-wasm" = {
        param($Directory)
        New-Project "console" "App" $Directory
        Assert-Output (Invoke-Tool $Node (Join-Path (Publish-Project $Directory "browser-wasm") "App.js")) "Hello, World!"
    }
}
# Zig links them, from a package that the SDK gets.
$CrossRids = if ($IsWindows) { "linux-x64", "linux-arm64", "linux-arm", "linux-armv6" } elseif ($NativeRid -eq "linux-x64") { "linux-arm", "linux-armv6" }
foreach ($Rid in $CrossRids)
{
    $Cases["console $Rid"] = {
        param($Directory, $Name)
        Assert-CrossPublishedApp $Directory $Name.Split(" ")[-1]
    }
}
if ($IsWindows)
{
    # It needs only LLVM, which is found before the tools are hidden. Nothing here runs the file.
    $LlvmBin = $env:LLVM_BIN ? $env:LLVM_BIN : (Join-Path $env:ProgramFiles "LLVM" "bin")
    $Cases["console wince"] = {
        param($Directory)
        New-Project "console" "App" $Directory
        Set-CheckVariable "LLVM_BIN" $LlvmBin
        try { $Publish = Publish-Project $Directory "wince" }
        finally { Set-CheckVariable "LLVM_BIN" $null }
        # A PE file: at 60 the place of its header, there "PE", the machine, and the subsystem (9 is Windows CE).
        $Bytes = [IO.File]::ReadAllBytes((Join-Path $Publish "App.exe"))
        $Start = [BitConverter]::ToInt32($Bytes, 60)
        if ([BitConverter]::ToUInt32($Bytes, $Start) -ne 0x4550 -or [BitConverter]::ToUInt16($Bytes, $Start + 4) -ne 0x1C0 -or
            [BitConverter]::ToUInt16($Bytes, $Start + 92) -ne 9) { throw "The application is not a Windows CE executable for ARM" }
        $script:Note = "Not run: there is no Windows CE here. The file is a Windows CE executable for ARM."
    }
}
foreach ($Preview in "p1", "p2", "p3")
{
    $Cases["console wasi-wasm $Preview"] = {
        param($Directory, $Name)
        $Preview = $Name.Split(" ")[-1]
        New-Project "console" "App" $Directory
        # Preview 2 is the default.
        $Publish = Publish-Project $Directory "wasi-wasm" ($Preview -eq "p2" ? @() : @("-p:WasiVersion=$Preview"))
        Assert-Output (Invoke-Tool ($Preview -eq "p3" ? $WasmtimeP3 : $Wasmtime) @("run", (Join-Path $Publish "App.wasm"))) "Hello, World!"
    }
}
foreach ($Rid in $NativeRid, "wasi-wasm", "browser-wasm")
{
    $Cases["web $Rid"] = {
        param($Directory, $Name)
        $Rid = $Name.Split(" ")[-1]
        New-Project "web" "SdkWebSmokeTest" $Directory -Added
        # The template as it is.
        $Publish = Publish-Project $Directory $Rid
        Assert-WebApp $Publish $Rid "Hello World!"
        # The application of the docs, which has a server for each host, with the builder of the template.
        Copy-Item (Join-Path $PSScriptRoot "smoke-test-sdk-web" "Program.cs") $Directory
        $Project = Join-Path $Directory "SdkWebSmokeTest.csproj"
        (Get-Content -Raw $Project).Replace("  </PropertyGroup>", "    <DefineConstants>`$(DefineConstants);TEMPLATE_BUILDER</DefineConstants>`n  </PropertyGroup>") | Set-Content -NoNewline -LiteralPath $Project
        $Publish = Publish-Project $Directory $Rid
        Assert-WebApp $Publish $Rid "Hello from ASP.NET Core"
    }
}
foreach ($Target in "wasi-wasm p2", "wasi-wasm p3", "browser-wasm")
{
    $Cases["webapiaot $Target"] = {
        param($Directory, $Name)
        $Rid = $Name.Split(" ")[1]
        New-Project "webapiaot" "SdkWebSmokeTest" $Directory -Added
        $Publish = Publish-Project $Directory $Rid ($Name -match "p3$" ? @("-p:WasiVersion=p3") : @())
        Set-CheckVariable "WASMTIME" ($Name -match "p3$" ? $WasmtimeP3 : $Wasmtime)
        # Its builder logs to the console.
        Assert-WebApp $Publish $Rid '{"id":1,"title":"Walk the dog","dueBy":null,"isComplete":false}' "/todos/1" "Request starting HTTP"
        Set-CheckVariable "WASMTIME" $null
    }
}
$Cases["blazorwasm"] = {
    param($Directory)
    # The namespace of a project with the name "App" would hide its component of that name.
    New-Project "blazorwasm" "BlazorApp" $Directory -Added
    $Publish = Publish-Project $Directory
    # The browser of the .NET SDK runs the template too.
    if (!(Get-ChildItem (Join-Path $Directory "obj") -Recurse -Filter "BlazorApp.ilc.rsp")) { throw "The application is not compiled with NativeAOT-LLVM" }
    Invoke-Tool $Node @((Join-Path $PSScriptRoot "test-release-blazor.mjs"), (Join-Path $Publish "wwwroot"), $Chrome) | Out-Null
}

$OldWasiSdk = Test-Path (Join-Path $HOME ".dotnet" "wasi-sdk")
$Results = [Collections.Generic.List[object]]::new()
Hide-InstalledTools
Push-Location $WorkPath
try
{
    foreach ($Name in $Cases.Keys)
    {
        if ($Name -notmatch $Case) { continue }
        Write-Host "`n==== $Name"
        $Watch = [Diagnostics.Stopwatch]::StartNew()
        $Problem = ""
        $Note = ""
        try { & $Cases[$Name] (Join-Path $WorkPath $Name.Replace(" ", "-")) $Name | Out-Null } catch { $Problem = "$_"; Write-Host "FAILED: $Problem" }
        $Results.Add([PSCustomObject]@{ Case = $Name; Result = $Problem ? "FAILED" : "passed"; Seconds = [int]$Watch.Elapsed.TotalSeconds; Problem = $Problem ? $Problem : $Note })
    }

    # All tools have to be in the NuGet cache.
    if (!$OldWasiSdk -and (Test-Path (Join-Path $HOME ".dotnet" "wasi-sdk")))
    {
        $Results.Add([PSCustomObject]@{ Case = "NuGet cache"; Result = "FAILED"; Seconds = 0; Problem = "A WASI SDK was downloaded to .dotnet/wasi-sdk" })
    }
    $Packages = @(Get-ChildItem (Join-Path $WorkPath "packages") -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match "nativeaot\.llvm|emscripten|zig" } |
        ForEach-Object { "$($_.Name) $((Get-ChildItem $_.FullName -Directory).Name -join ', ')" })
}
finally
{
    Pop-Location
    foreach ($Name in $SavedVariables.Keys) { [Environment]::SetEnvironmentVariable($Name, $SavedVariables[$Name]) }
}

Write-Host "`nPackages:`n  $($Packages -join "`n  ")"
$Results | Format-Table -AutoSize -Wrap | Out-String | Write-Host
if (!$Results) { throw "No case matches '$Case'" }
if ($Results | Where-Object Result -eq "FAILED")
{
    Write-Host "The projects are in '$WorkPath'"
    exit 1
}
if (!$Keep) { Remove-Item -Recurse -Force $WorkPath }
exit 0
