# Tests the NativeAOT-LLVM packages produced by the build: publishes small applications
# against them, the same way a user's project consumes them, and runs the results.
[CmdletBinding(PositionalBinding=$false)]
param(
    [ValidateSet("browser","wasi","win","linux","osx")][string]$TargetOS = "browser",
    [string]$Config = "Release",
    # Defaults to the packages produced by this repository's build.
    [string]$PackagesPath = $null,
    [string]$AppConfig = "Release",
    # The applications to test: the smoke tests, the tests of runtime async, or those of the cooperative threads of WASI preview 3.
    [ValidateSet("smoke-test","runtime-async-test","wasi-p3-threads-test")][string]$Test = "smoke-test",
    # Compile the application with GC stress: a GC at each safe point, the first time it is reached.
    # Only the runtime-async-test supports this.
    [switch]$GcStress,
    # Runs the Linux applications that "-TargetOS linux" published on Windows into this directory.
    [string]$RunPublished = "",
    # "arm" or "armv6" with "-TargetOS linux" publishes for linux-arm or linux-armv6 and runs the applications in QEMU as a
    # Cortex-A7 or an ARM1176, with the libraries of the sysroot in "-Sysroot".
    [ValidateSet("","arm","armv6")][string]$Arch = "",
    [string]$Sysroot = $env:ROOTFS_DIR
)
$ErrorActionPreference = "Stop"

# Runs a published application for linux-arm or linux-armv6 in QEMU, after checking that one for linux-armv6 has no
# instructions that an ARM1176 lacks.
function Invoke-Arm32Application([string]$App)
{
    if ($Arch -eq "armv6")
    {
        & python3 (Join-Path $PSScriptRoot ".." ".." "embedded" "validate-instructions.py") linux-armv6 $App --strict | Write-Host
        if ($LastExitCode -ne 0)
        {
            Write-Error "'$App' has instructions that ARMv6 lacks"
        }
    }
    & timeout 600 qemu-arm-static -cpu ($Arch -eq "armv6" ? "arm1176" : "cortex-a7") -L $Sysroot $App 2>&1
}

# "-TargetOS linux" on Windows publishes the applications, which Zig links, and a Linux machine then runs them.
if ($RunPublished)
{
    $Apps = @(Get-ChildItem $RunPublished -Directory)
    if (!$Apps) { Write-Error "No applications in '$RunPublished'" }
    foreach ($Directory in $Apps)
    {
        # The one file without an extension is the application.
        $App = @(Get-ChildItem $Directory.FullName -File | Where-Object { !$_.Extension })
        if ($App.Count -ne 1) { Write-Error "Expected one application in '$($Directory.FullName)', found $($App.Count)" }
        # A file that was published on Windows is not executable.
        chmod +x $App[0].FullName
        if ($App[0].Name -eq "SdkWebSmokeTest")
        {
            $Output = & timeout 600 node (Join-Path $PSScriptRoot "smoke-test-sdk-web" "run.mjs") $Directory.FullName linux-x64 2>&1 | ForEach-Object { "$_" }
        }
        elseif ($Arch)
        {
            $Output = Invoke-Arm32Application $App[0].FullName | ForEach-Object { "$_" }
        }
        else
        {
            $Output = & timeout 600 $App[0].FullName 2>&1 | ForEach-Object { "$_" }
        }
        $ExitCode = $LastExitCode
        $Output | Write-Host
        if (($Output -notcontains "PASSED") -or ($ExitCode -ne 100))
        {
            Write-Error "'$($Directory.Name)' failed with exit code $ExitCode"
        }
        Write-Host "The test '$($Directory.Name)' published on Windows passed"
    }
    exit 0
}

$RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
if (!$PackagesPath)
{
    $PackagesPath = Join-Path $RepoRoot "artifacts" "packages" $Config "Shipping"
}
$PackagesPath = (Resolve-Path $PackagesPath).Path

# All of the packages must have the same version; take it from the build integration package.
$IlcPackage = Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -match "^Microsoft\.DotNet\.ILCompiler\.LLVM\.\d" -and $_.Name -notlike "*.symbols.nupkg" } | Select-Object -First 1
if (!$IlcPackage)
{
    Write-Error "Microsoft.DotNet.ILCompiler.LLVM package not found in '$PackagesPath'"
}
$PackageVersion = $IlcPackage.BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)
# Native targets are tested on the host's own architecture.
$HostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$IsNative = $TargetOS -in "win", "linux", "osx"
$HostRid = "$($IsWindows ? 'win' : $IsMacOS ? 'osx' : 'linux')-$HostArch"
$IsArm32 = $Arch -ne ""
$IsCross = $IsWindows -and $TargetOS -eq "linux"
$TargetRid = $IsArm32 ? "linux-$Arch" : $IsNative ? "$TargetOS-$HostArch" : "$TargetOS-wasm"
# On Windows, the applications for linux-armv6 are published here and run by "-RunPublished" on Linux.
$RunInQemu = $IsArm32 -and $IsLinux
Write-Host "Testing the $TargetRid packages of version $PackageVersion from '$PackagesPath'"

# The applications are built outside of the repository's build infrastructure, with their own package cache,
# so that neither the repo-level MSBuild files nor previously restored packages of the same version leak in.
$WorkDir = Join-Path $RepoRoot "artifacts" "naot-llvm-$Test" $TargetOS
if (Test-Path $WorkDir)
{
    Remove-Item -Recurse -Force $WorkDir
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null

# The packages with the ids for nuget.org, and the MSBuild SDKs.
$SdkPackagesPath = Join-Path $WorkDir "sdk-packages"
& (Join-Path $PSScriptRoot "create-sdk-packages.ps1") -PackagesPath $PackagesPath -OutputPath $SdkPackagesPath

# The clang for native apps. Its package may not be published yet: the workflow then puts it next to the others.
if ($IsNative -and $env:CI -and $Test -eq "smoke-test" -and !(Test-Path (Join-Path $PackagesPath "GerardSmit.NativeAOT.LLVM.Clang.*")))
{
    & (Join-Path $PSScriptRoot "create-clang-packages.ps1") -Rids $HostRid -OutputPath $SdkPackagesPath -DeleteArchives -PublishedOn nuget.org `
        -ArchivesPath (Join-Path ([IO.Path]::GetTempPath()) "llvm-archives")
}

"<Project />" > (Join-Path $WorkDir "Directory.Build.props")
"<Project />" > (Join-Path $WorkDir "Directory.Build.targets")
"<Project />" > (Join-Path $WorkDir "Directory.Packages.props")
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="packages" />
  </config>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="$PackagesPath" />
    <add key="local-nativeaot-llvm-sdk" value="$SdkPackagesPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
</configuration>
"@ > (Join-Path $WorkDir "NuGet.config")

$Dotnet = Join-Path $RepoRoot ($IsWindows ? "dotnet.cmd" : "dotnet.sh")

# NUGET_PACKAGES (which the repository's scripts can set) overrides the package folder of the NuGet.config above.
# Every build has the same development version, so a shared cache would serve the packages of an earlier build.
$env:NUGET_PACKAGES = Join-Path $WorkDir "packages"

# A build process which stays around keeps the build tasks of the packages loaded, and with that locked:
# the next run of this script could not remove its working directory.
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

function Get-NodeExecutable
{
    $Node = $env:NODEJS_EXECUTABLE
    if (!$Node -and $env:EMSDK_NODE) { $Node = $env:EMSDK_NODE }
    if (!$Node -and $env:EMSDK)
    {
        $Node = Get-ChildItem (Join-Path $env:EMSDK "node") -Recurse -Include "node.exe","node" -File -ErrorAction SilentlyContinue |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (!$Node) { $Node = "node" }
    return $Node
}

# Publishes the application in the directory "$SourceName" next to this script and runs it.
# "$EntryFile" is the JS file to run for an application which is started from JS.
# "$Dehydrated" tells whether the compiler should dehydrate the data of the application (IlcDehydrate).
# "$EhModel" is the exception handling model that the compiler must have been asked for, when it is not the default.
# "$MSBuildSdk" builds the application with the MSBuild SDK of the packages instead of references to them.
function Test-Application([string]$SourceName, [string]$ProjectName, [string]$EntryFile = $null, [bool]$Dehydrated = $false, [string[]]$PublishArgs = @(), [string]$Variant = "", [string]$EhModel = "", [string[]]$WasiArgs = @(), [switch]$WasiPreview3, [switch]$MSBuildSdk)
{
    # The project lives in a subdirectory so that the package cache (see NuGet.config above) is not
    # picked up by the default item globs of the project.
    $AppDir = Join-Path $WorkDir "$SourceName$Variant"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot $SourceName "*") $AppDir
    if ($MSBuildSdk) { ConvertTo-SdkProject (Join-Path $AppDir "$ProjectName.csproj") }

    $PublishDir = Join-Path $WorkDir "publish" "$SourceName$Variant"

    Push-Location $AppDir
    try
    {
        # The instruction check needs the symbols that tell code and data apart.
        if ($IsArm32) { $PublishArgs += "-p:StripSymbols=false" }
        & $Dotnet publish "$ProjectName.csproj" -r $TargetRid -c $AppConfig -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" "-p:GcStress=$GcStress" -bl:publish.binlog @PublishArgs
        if ($LastExitCode -ne 0)
        {
            Write-Error "Publishing '$ProjectName' failed"
        }

        $IsDehydrated = [bool](Get-ChildItem (Join-Path $AppDir 'obj') -Recurse -Filter "$ProjectName.ilc.rsp" -File | Select-String '^--dehydrate$')
        if ($IsDehydrated -ne $Dehydrated)
        {
            Write-Error "Publishing '$ProjectName' $($Dehydrated ? 'did not dehydrate' : 'dehydrated') its data"
        }

        if ($EhModel -and !(Get-ChildItem (Join-Path $AppDir 'obj') -Recurse -Filter "$ProjectName.ilc.rsp" -File | Select-String "^--codegenopt:LlvmExceptionHandlingModel=$EhModel$"))
        {
            Write-Error "Publishing '$ProjectName' did not use the '$EhModel' exception handling model"
        }

        if ($IsNative)
        {
            # The SDK also restores its own compiler. A successful publish can silently use that one.
            if (!(Get-ChildItem (Join-Path $AppDir 'obj') -Recurse -Filter "$ProjectName.data.bc" -File))
            {
                Write-Error "Publishing '$ProjectName' did not produce LLVM bitcode"
            }
            $App = Join-Path $PublishDir "$ProjectName$($IsWindows -and !$IsArm32 ? '.exe' : '')"
            if ($RunInQemu)
            {
                $Output = Invoke-Arm32Application $App | ForEach-Object { "$_" }
            }
            elseif ($IsLinux)
            {
                # A hung application fails the step after ten minutes instead of stalling the job.
                $Output = & timeout 600 $App 2>&1 | ForEach-Object { "$_" }
            }
            else
            {
                $Output = & $App 2>&1 | ForEach-Object { "$_" }
            }
        }
        elseif ($TargetOS -eq "browser")
        {
            $Node = Get-NodeExecutable
            $FileToRun = Join-Path $PublishDir ($EntryFile ? $EntryFile : "$ProjectName.js")

            # V8 on x64 disables WebAssembly SIMD when SSSE3 is unavailable.
            $NodeArgs = @()
            if ($Variant -eq "-scalar" -and $HostArch -eq "x64") { $NodeArgs += "--no-enable-ssse3" }
            Write-Host "Running: $Node $NodeArgs $FileToRun"
            $Output = & $Node @NodeArgs $FileToRun 2>&1 | ForEach-Object { "$_" }
        }
        elseif ($EntryFile)
        {
            # A module or component run by a JS file: one next to this script (the WASI of Node.js), or one that the application
            # publishes, which starts the host and sends the requests.
            $Node = Get-NodeExecutable
            $FileToRun = Join-Path $PSScriptRoot $EntryFile
            if (!(Test-Path $FileToRun)) { $FileToRun = Join-Path $PublishDir $EntryFile }
            $Module = Join-Path $PublishDir "$ProjectName.wasm"
            Write-Host "Running: $Node $FileToRun $Module"
            $Output = & $Node $FileToRun $Module 2>&1 | ForEach-Object { "$_" }
        }
        elseif ($WasiPreview3)
        {
            # Without DOTNET_WASI_PRINT_EXIT_CODE: a preview 3 application passes its exit code on to the host.
            $Wasmtime = $env:WASMTIME_P3 ? $env:WASMTIME_P3 : "wasmtime"
            Write-Host "Running: $Wasmtime run $WasiArgs $(Join-Path $PublishDir "$ProjectName.wasm")"
            $Output = & $Wasmtime run @WasiArgs (Join-Path $PublishDir "$ProjectName.wasm") 2>&1 | ForEach-Object { "$_" }
        }
        else
        {
            # WebAssembly exceptions are off by default in wasmtime before version 47.
            $EngineArgs = $EhModel -eq "wasm" ? @("-W", "exceptions=y") : @()
            Write-Host "Running: wasmtime run $EngineArgs -S http --env DOTNET_WASI_PRINT_EXIT_CODE=1 $WasiArgs $(Join-Path $PublishDir "$ProjectName.wasm")"
            $Output = & wasmtime run @EngineArgs -S http --env DOTNET_WASI_PRINT_EXIT_CODE=1 @WasiArgs (Join-Path $PublishDir "$ProjectName.wasm") 2>&1 | ForEach-Object { "$_" }
        }
        $ExitCode = $LastExitCode

        # WASI only tells the host whether the application succeeded; the actual exit code is printed instead.
        $ExitCodeMarker = $Output | Select-String -Pattern '^WASM EXIT (-?\d+)$' | Select-Object -Last 1
        if (($TargetOS -eq "wasi") -and $ExitCodeMarker)
        {
            $ExitCode = [int]$ExitCodeMarker.Matches[0].Groups[1].Value
        }

        $Output | Write-Host
        Write-Host "Exit code: $ExitCode"

        if (($Output -notcontains "PASSED") -or ($ExitCode -ne 100))
        {
            Write-Error "'$ProjectName' failed (expected the output to contain 'PASSED' and the exit code to be 100)"
        }
        Write-Host "The $TargetRid test '$ProjectName' ($AppConfig) passed"
    }
    finally
    {
        Pop-Location
    }
}

# Runs the tests of the MSBuild SDKs. In CI without the installed Emscripten and WASI SDKs, so that the restore has to get their
# packages. The applications that reference the packages of the compiler themselves use the installed ones.
function Test-WithoutTools([scriptblock]$Tests)
{
    if (!$env:CI)
    {
        # The packages are several hundred MB.
        & $Tests
        return
    }

    # Those of the WASI SDK may not be published yet. The archives are next to the installed SDKs.
    if ($TargetOS -eq "wasi" -and !(Test-Path (Join-Path $SdkPackagesPath "*.WasiSdk.*")))
    {
        & (Join-Path $PSScriptRoot "create-wasi-sdk-packages.ps1") -Rids "$($IsWindows ? 'win' : $IsMacOS ? 'osx' : 'linux')-$HostArch" -ArchivesPath (Split-Path $env:WASI_SDK_PATH) -OutputPath $SdkPackagesPath
    }

    $Saved = @{}
    # The Node.js that runs the applications can come from the installed Emscripten.
    $Node = Get-NodeExecutable
    foreach ($Name in "EMSDK", "EMSDK_PYTHON", "WASI_SDK_PATH", "WASI_SDK_PATH_35", "IlcWasiSdkDownload", "NODEJS_EXECUTABLE")
    {
        $Saved[$Name] = [Environment]::GetEnvironmentVariable($Name)
        [Environment]::SetEnvironmentVariable($Name, ($Name -eq "NODEJS_EXECUTABLE") ? $Node : $null)
    }
    try
    {
        & $Tests
    }
    finally
    {
        foreach ($Name in $Saved.Keys) { [Environment]::SetEnvironmentVariable($Name, $Saved[$Name]) }
    }

    # Each target only gets its own tools, and all of them are in the NuGet cache.
    $EmscriptenPackages = @(Get-ChildItem $env:NUGET_PACKAGES -Directory -Filter "microsoft.net.runtime.emscripten.*")
    $WasiSdkPackages = @(Get-ChildItem $env:NUGET_PACKAGES -Directory -Filter "gerardsmit.nativeaot.llvm.wasisdk.*")
    $ClangPackages = @(Get-ChildItem $env:NUGET_PACKAGES -Directory -Filter "gerardsmit.nativeaot.llvm.clang.*")
    if ([bool]$EmscriptenPackages -ne ($TargetOS -eq "browser") -or [bool]$WasiSdkPackages -ne ($TargetOS -eq "wasi") -or [bool]$ClangPackages -ne $IsNative)
    {
        Write-Error "The restore for $TargetRid got these packages of tools: '$($EmscriptenPackages.Name)' '$($WasiSdkPackages.Name)' '$($ClangPackages.Name)'"
    }
    $DownloadedSdks = Join-Path $HOME ".dotnet" "wasi-sdk"
    if (Test-Path $DownloadedSdks)
    {
        Write-Error "The MSBuild SDK downloaded a WASI SDK to '$DownloadedSdks'"
    }
    foreach ($Package in $EmscriptenPackages + $WasiSdkPackages + $ClangPackages)
    {
        $Size = (Get-ChildItem $Package.FullName -Recurse -File | Where-Object { $_.Extension -ne ".nupkg" } | Measure-Object Length -Sum).Sum
        Write-Host "$($Package.Name): $([Math]::Round($Size / 1MB)) MB"
    }
}

# Changes a project that references the packages into one that uses the MSBuild SDK, which selects the compiler and brings
# the packages. The library for ASP.NET Core stays without a version, and the one for WASI comes with the WIT files.
function ConvertTo-SdkProject([string]$Project)
{
    $Text = Get-Content -Raw $Project
    $Text = $Text -replace 'Sdk="Microsoft\.NET\.Sdk(\.BlazorWebAssembly)?"', "Sdk=`"GerardSmit.NativeAOT.LLVM`$1/$PackageVersion`""
    $Text = $Text -replace 'Sdk="Microsoft\.NET\.Sdk\.Razor"', "Sdk=`"GerardSmit.NativeAOT.LLVM.Web/$PackageVersion`""
    $Text = $Text -replace '(?m)^.*(<PackageReference Include="(runtime\..*)?Microsoft\.DotNet\.ILCompiler\.LLVM(\.Wasi)?"|<PublishTrimmed>|<SelfContained>|<MSBuildEnableWorkloadResolver>|<UseAppHost>|<PublishAot>|<NativeCodeGen>).*\r?\n', ''
    $Text = $Text -replace 'Include="Microsoft\.DotNet\.ILCompiler\.LLVM\.AspNetCore" Version="[^"]*"', 'Include="GerardSmit.NativeAOT.LLVM.AspNetCore"'
    if ($Text -match 'Microsoft\.DotNet\.ILCompiler' -or $Text -notmatch 'GerardSmit') { Write-Error "Cannot convert '$Project'" }
    Set-Content -NoNewline -Path $Project -Value $Text
}

# The project file of the docs, in a new folder: published to the default directory and run there, without any setting.
# "$Added" keeps the SDK of .NET and adds the one of the packages to it. "$Properties" goes into the project file.
# "$Compiler" is the one that the application must have been compiled with: "llvm", "ryujit" or "none", a normal .NET application.
# "$ExpectedOutput" are regular expressions that lines of the output must match.
function Test-Sdk([string]$SourceName, [string]$ProjectName, [string[]]$PublishArgs = @(), [string]$ExpectedError = "", [switch]$Added, [string]$Properties = "", [string]$Compiler = "llvm", [string[]]$ExpectedOutput = @())
{
    $script:SdkCase++
    $AppDir = Join-Path $WorkDir "$SourceName-$($script:SdkCase)"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot $SourceName "*") $AppDir
    $Project = Join-Path $AppDir "$ProjectName.csproj"
    $Text = (Get-Content -Raw $Project).Replace("{VERSION}", $PackageVersion)
    if ($Added)
    {
        $Text = $Text -replace '<Project Sdk="GerardSmit\.NativeAOT\.LLVM(.*)/.*">', "<Project Sdk=`"Microsoft.NET.Sdk`$1`">`n  <Sdk Name=`"GerardSmit.NativeAOT.LLVM`" Version=`"$PackageVersion`" />"
    }
    if ($Properties)
    {
        $Text = $Text.Replace("  </PropertyGroup>", "    $Properties`n  </PropertyGroup>")
    }
    Set-Content -NoNewline -Path $Project -Value $Text
    $Description = "'$ProjectName'$($Added ? ' next to the SDK of .NET' : '')$($Properties ? " with $Properties" : '')"

    Push-Location $AppDir
    try
    {
        # A native application is for this machine without "-r".
        $RidArgs = $IsNative ? @() : @("-r", $TargetRid)
        $Output = & $Dotnet publish @RidArgs -bl:publish.binlog @PublishArgs | ForEach-Object { "$_" }
        $ExitCode = $LastExitCode
        $Output | Write-Host
        if ($ExpectedError)
        {
            if ($ExitCode -eq 0 -or !($Output | Select-String "error ${ExpectedError}:" -Quiet))
            {
                Write-Error "Publishing '$ProjectName' with '$PublishArgs' did not fail with $ExpectedError"
            }
            Write-Host "Publishing '$ProjectName' with '$PublishArgs' failed with $ExpectedError, as it should"
            return
        }
        if ($ExitCode -ne 0)
        {
            Write-Error "Publishing $Description with the MSBuild SDK failed"
        }
        if ($Output | Select-String "warning (MSB4011|NAOTLLVM\d+|NETSDK\d+):" -Quiet)
        {
            Write-Error "Publishing $Description with the MSBuild SDK has warnings"
        }
        # Another compiler makes a working application too.
        if ($IsNative)
        {
            $Used = (Get-ChildItem 'obj' -Recurse -Filter "$ProjectName.data.bc" -File) ? "llvm" : (Get-ChildItem 'obj' -Recurse -Filter "$ProjectName.ilc.rsp" -File) ? "ryujit" : "none"
            if ($Used -ne $Compiler)
            {
                Write-Error "Publishing $Description with the MSBuild SDK used the compiler '$Used' instead of '$Compiler'"
            }
            # The machine can have a clang too. The first line of this file starts with the path of the one that was used.
            if ($Compiler -eq "llvm" -and !(Get-ChildItem 'obj' -Recurse -Filter "$ProjectName.clang.txt" -File | Select-String 'gerardsmit\.nativeaot\.llvm\.clang\.' -Quiet))
            {
                Write-Error "Publishing $Description with the MSBuild SDK did not use the clang of the package"
            }
        }

        # A normal application has no runtime identifier.
        $PublishDir = $Compiler -eq "none" ? (Join-Path $AppDir "bin" "Release" "net11.0" "publish") : (Join-Path $AppDir "bin" "Release" "net11.0" $TargetRid "publish")
        if ($SourceName -eq "smoke-test-sdk-web")
        {
            # The names of the types of Kestrel would be in the module.
            if (!$IsNative -and (Get-ChildItem $PublishDir -Filter "*.wasm" -File | Select-String "KestrelServerImpl" -CaseSensitive -Encoding latin1 -List))
            {
                Write-Error "The module of $Description contains Kestrel"
            }
            $Output = & (Get-NodeExecutable) (Join-Path $PSScriptRoot $SourceName "run.mjs") $PublishDir $TargetRid 2>&1
        }
        elseif ($Compiler -eq "none")
        {
            $Output = & $Dotnet (Join-Path $PublishDir "$ProjectName.dll") 2>&1
        }
        elseif ($IsNative)
        {
            $Output = & (Join-Path $PublishDir "$ProjectName$($IsWindows ? '.exe' : '')") 2>&1
        }
        elseif ($TargetOS -eq "browser")
        {
            $Output = & (Get-NodeExecutable) (Join-Path $PublishDir "$ProjectName.js") 2>&1
        }
        else
        {
            $Output = & wasmtime run (Join-Path $PublishDir "$ProjectName.wasm") 2>&1
        }
        $ExitCode = $LastExitCode
        $Output = @($Output | ForEach-Object { "$_" })
        $Output | Write-Host

        # WASI only tells the host whether the application succeeded, so it is not 100 there.
        $CheckExitCode = $TargetOS -ne "wasi" -or $SourceName -eq "smoke-test-sdk-web"
        if (($Output -notcontains "PASSED") -or ($CheckExitCode -and $ExitCode -ne 100))
        {
            Write-Error "$Description failed with exit code $ExitCode"
        }
        foreach ($Expected in $ExpectedOutput)
        {
            if (!($Output -match $Expected)) { Write-Error "The output of $Description has no line that matches '$Expected'" }
        }
        Write-Host "The $TargetRid test $Description passed"
    }
    finally
    {
        Pop-Location
    }
}

# Runs the published smoke test again in the mode which reads stdin asynchronously. It writes "TIMER" once a timer has
# fired while the read was pending; only then does it get its input.
function Test-AsyncStdin([string]$Wasm)
{
    $Start = [System.Diagnostics.ProcessStartInfo]::new("wasmtime")
    foreach ($Argument in "run", "-S", "http", $Wasm, "stdin") { $Start.ArgumentList.Add($Argument) }
    $Start.RedirectStandardInput = $true
    $Start.RedirectStandardOutput = $true
    $Start.StandardInputEncoding = [System.Text.UTF8Encoding]::new($false)

    Write-Host "Running: wasmtime run -S http $Wasm stdin"
    $Process = [System.Diagnostics.Process]::Start($Start)
    try
    {
        $Passed = $false
        while ($true)
        {
            $Line = $Process.StandardOutput.ReadLineAsync()
            if (!$Line.Wait([TimeSpan]::FromSeconds(60)))
            {
                Write-Error "Reading stdin asynchronously timed out"
            }
            if ($null -eq $Line.Result) { break }

            Write-Host $Line.Result
            if ($Line.Result -eq "TIMER")
            {
                $Process.StandardInput.WriteLine("hello")
                $Process.StandardInput.Close()
            }
            if ($Line.Result -eq "PASSED") { $Passed = $true }
        }

        if (!$Passed)
        {
            Write-Error "Reading stdin asynchronously failed"
        }
    }
    finally
    {
        if (!$Process.HasExited) { $Process.Kill() }
    }
}

# Publishes the server project of a Blazor Web App, on the .NET of the host. The client project, which it references, is
# compiled by NativeAOT-LLVM, and the server prerenders the components of the client and serves it. The test of the
# server (run-in-browser.mjs) starts it and drives the page in a headless Chrome.
function Test-BlazorWebApp
{
    $AppDir = Join-Path $WorkDir "smoke-test-blazor-webapp"
    $PublishDir = Join-Path $WorkDir "publish" "smoke-test-blazor-webapp"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot "smoke-test-blazor-webapp" "*") $AppDir

    Push-Location (Join-Path $AppDir "Server")
    try
    {
        & $Dotnet publish "BlazorWebAppServer.csproj" -c $AppConfig -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" -bl:publish.binlog
        if ($LastExitCode -ne 0)
        {
            Write-Error "Publishing 'BlazorWebAppServer' failed"
        }

        # The SDK also restores its own compiler. A successful publish can silently use that one.
        if (!(Get-ChildItem (Join-Path $AppDir "Client" "obj") -Recurse -Filter "BlazorWebAppClient.ilc.rsp" -File))
        {
            Write-Error "Publishing 'BlazorWebAppServer' did not compile the client with NativeAOT-LLVM"
        }

        $LocalDotnet = Join-Path $RepoRoot ".dotnet" ($IsWindows ? "dotnet.exe" : "dotnet")
        $env:BLAZOR_WEBAPP_DOTNET = (Test-Path $LocalDotnet) ? $LocalDotnet : (Get-Command dotnet).Source
        $FileToRun = Join-Path $PublishDir "run-in-browser.mjs"
        $Node = Get-NodeExecutable
        Write-Host "Running: $Node $FileToRun"
        $Output = & $Node $FileToRun 2>&1 | ForEach-Object { "$_" }
        $ExitCode = $LastExitCode

        $Output | Write-Host
        Write-Host "Exit code: $ExitCode"
        if (($Output -notcontains "PASSED") -or ($ExitCode -ne 100))
        {
            Write-Error "'BlazorWebAppServer' failed (expected the output to contain 'PASSED' and the exit code to be 100)"
        }
        Write-Host "The $TargetRid test 'BlazorWebAppServer' ($AppConfig) passed"
    }
    finally
    {
        Pop-Location
    }
}

# Publishes an application the way a user's project does, with extra properties, and checks which files the publish
# directory has: the output of the linker, with the files next to it that it links.
function Test-PublishedFiles([string]$SourceName, [string]$ProjectName, [string[]]$PublishArgs, [string[]]$ExpectedFiles)
{
    # Each case has a directory of its own: the intermediate output of a build with another output type must not be reused.
    $script:PublishedFilesCase++
    $AppDir = Join-Path $WorkDir "files-$SourceName-$($script:PublishedFilesCase)"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot $SourceName "*") $AppDir
    $PublishDir = Join-Path $WorkDir "publish" "files-$SourceName-$($ExpectedFiles -join '-')"

    Push-Location $AppDir
    try
    {
        & $Dotnet publish "$ProjectName.csproj" -r $TargetRid -c $AppConfig -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" @PublishArgs
        if ($LastExitCode -ne 0)
        {
            Write-Error "Publishing '$ProjectName' with '$PublishArgs' failed"
        }
        foreach ($File in $ExpectedFiles)
        {
            if (!(Test-Path (Join-Path $PublishDir $File)))
            {
                Write-Error "Publishing '$ProjectName' with '$PublishArgs' did not produce '$File'"
            }
        }
        Write-Host "The $TargetRid publish of '$ProjectName' with '$PublishArgs' produced $($ExpectedFiles -join ', ')"
    }
    finally
    {
        Pop-Location
    }
}

# Projects with old names of properties: checks the optimization option that ILC gets ("--Ot", "--Os" or none) and the
# warning (a pattern, or empty for no warning). This only writes the response file, so it is quick.
function Test-RenamedProperties([string[]]$Properties, [string]$ExpectedOption, [string]$ExpectedWarning)
{
    $AppDir = Join-Path $WorkDir "renamed-properties"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot "smoke-test" "*") $AppDir

    Push-Location $AppDir
    try
    {
        $Output = & $Dotnet build "SmokeTest.csproj" -t:WriteIlcRspFileForCompilation -r $TargetRid -c Release "-p:IlcLlvmPackageVersion=$PackageVersion" @Properties
        if ($LastExitCode -ne 0)
        {
            $Output | Write-Host
            Write-Error "Writing the response file with '$Properties' failed"
        }
        $Options = (Get-ChildItem 'obj' -Recurse -Filter "SmokeTest.ilc.rsp" -File | Select-String '^--O[st]$').Line -join ' '
        if ($Options -cne $ExpectedOption)
        {
            Write-Error "ILC got the optimization option '$Options' with '$Properties', not '$ExpectedOption'"
        }
        # MSBuild repeats the warnings at the end of the build.
        $Warnings = @($Output | Select-String 'warning NAOTLLVM001: (.*)' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Select-Object -Unique)
        if ($ExpectedWarning ? ($Warnings.Count -ne 1 -or $Warnings[0] -notmatch $ExpectedWarning) : ($Warnings.Count -ne 0))
        {
            Write-Error "The warnings with '$Properties' are '$Warnings', not '$ExpectedWarning'"
        }
        Write-Host "The $TargetRid response file with '$Properties' is right"
    }
    finally
    {
        Pop-Location
    }
}

# Publishes a component with async exports for WASI preview 3, and calls them.
function Test-WasiAsyncExports([switch]$Threads)
{
    $AppDir = Join-Path $WorkDir "smoke-test-wasi-p3-exports"
    $PublishDir = Join-Path $WorkDir "publish" "smoke-test-wasi-p3-exports"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot "smoke-test-wasi-p3-exports" "*") $AppDir

    Push-Location $AppDir
    try
    {
        & $Dotnet publish "WasiPreview3Exports.csproj" -r $TargetRid -c $AppConfig -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" "-p:WasmEnableThreads=$([bool]$Threads)" -bl:publish.binlog
        if ($LastExitCode -ne 0)
        {
            Write-Error "Publishing 'WasiPreview3Exports' failed"
        }
        $Wasmtime = $env:WASMTIME_P3 ? $env:WASMTIME_P3 : "wasmtime"
        & (Join-Path $PSScriptRoot "test-wasi-p3-exports.ps1") -Component (Join-Path $PublishDir "WasiPreview3Exports.wasm") -Wasmtime $Wasmtime -Threads:$Threads
        Write-Host "The $TargetRid test 'WasiPreview3Exports' ($AppConfig) passed"
    }
    finally
    {
        Pop-Location
    }
}

# Publishes two components for WASI preview 3 that call each other through generated bindings, with async functions, streams
# and futures, and runs them.
function Test-WasiStreams
{
    $PublishDir = Join-Path $WorkDir "publish" "smoke-test-wasi-p3-streams"
    foreach ($Part in "Client", "Peer")
    {
        $AppDir = Join-Path $WorkDir "smoke-test-wasi-p3-streams-$Part"
        New-Item -ItemType Directory -Force $AppDir | Out-Null
        Copy-Item -Recurse -Force (Join-Path $PSScriptRoot "smoke-test-wasi-p3-streams" "*") $AppDir
        Push-Location $AppDir
        try
        {
            & $Dotnet publish "WasiPreview3Streams.csproj" -r $TargetRid -c $AppConfig -o "$PublishDir-$Part" "-p:IlcLlvmPackageVersion=$PackageVersion" "-p:Part=$Part" -bl:publish.binlog
            if ($LastExitCode -ne 0)
            {
                Write-Error "Publishing 'WasiPreview3Streams' ($Part) failed"
            }
        }
        finally
        {
            Pop-Location
        }
    }
    & (Join-Path $PSScriptRoot "test-wasi-p3-streams.ps1") -Client "$PublishDir-Client/WasiPreview3Streams.wasm" -Peer "$PublishDir-Peer/WasiPreview3Streams.wasm" `
        -Output "$PublishDir-Client/Composed.wasm" -Wasmtime ($env:WASMTIME_P3 ? $env:WASMTIME_P3 : "wasmtime") -Node (Get-NodeExecutable)
    Write-Host "The $TargetRid test 'WasiPreview3Streams' ($AppConfig) passed"
}

# WASM has no relative pointers, so only the native targets can dehydrate data. Outside of Windows they do by default.
$DehydratesByDefault = $IsNative -and $TargetOS -ne "win"

# Publishes the application in the directory "$SourceName" for Linux with the MSBuild SDK, into a directory for "-RunPublished".
function Publish-ForLinux([string]$SourceName, [string]$ProjectName, [string]$Variant = "", [string[]]$PublishArgs = @(), [string]$ExpectedError = "", [string]$Rid = $TargetRid)
{
    $AppDir = Join-Path $WorkDir "$SourceName$Variant"
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PSScriptRoot $SourceName "*") $AppDir
    $Project = Join-Path $AppDir "$ProjectName.csproj"
    if ((Get-Content -Raw $Project).Contains("{VERSION}"))
    {
        Set-Content -NoNewline -Path $Project -Value (Get-Content -Raw $Project).Replace("{VERSION}", $PackageVersion)
    }
    else
    {
        ConvertTo-SdkProject $Project
    }
    $PublishDir = Join-Path $WorkDir "apps" "$SourceName$Variant"

    Push-Location $AppDir
    try
    {
        $Output = & $Dotnet publish "$ProjectName.csproj" -r $Rid -c $AppConfig -o $PublishDir -bl:publish.binlog @PublishArgs | ForEach-Object { "$_" }
        $ExitCode = $LastExitCode
        $Output | Write-Host
        if ($ExpectedError)
        {
            if ($ExitCode -eq 0 -or !($Output | Select-String "error ${ExpectedError}:" -Quiet))
            {
                Write-Error "Publishing '$ProjectName' with '$PublishArgs' did not fail with $ExpectedError"
            }
            Write-Host "Publishing '$ProjectName' with '$PublishArgs' failed with $ExpectedError, as it should"
            return
        }
        if ($ExitCode -ne 0 -or ($Output | Select-String "warning (MSB4011|NAOTLLVM\d+|NETSDK\d+):" -Quiet))
        {
            Write-Error "Publishing '$ProjectName' for $TargetRid failed or has warnings"
        }
        # LLVM compiled the application and Zig linked it, each from its package.
        if (!(Get-ChildItem 'obj' -Recurse -Filter "$ProjectName.clang.txt" -File | Select-String 'gerardsmit\.nativeaot\.llvm\.clang\.' -Quiet) -or
            !(Get-ChildItem 'obj' -Recurse -Filter "zig.rsp" -File))
        {
            Write-Error "Publishing '$ProjectName' for $TargetRid did not use clang and Zig of the packages"
        }
    }
    finally
    {
        Pop-Location
    }
}

if ($IsCross -and $IsArm32)
{
    # The instruction check of "-RunPublished" needs the symbols.
    Publish-ForLinux "smoke-test" "SmokeTest" -PublishArgs "-p:StripSymbols=false"
    Publish-ForLinux "smoke-test-json" "SmokeTestJson" -PublishArgs "-p:StripSymbols=false"
}
elseif ($IsCross)
{
    Publish-ForLinux "smoke-test" "SmokeTest"
    Publish-ForLinux "smoke-test" "SmokeTest" -Variant "-lto" -PublishArgs "-p:IlcLlvmLto=thin"
    Publish-ForLinux "smoke-test-sdk-web" "SdkWebSmokeTest"
    Publish-ForLinux "smoke-test-sdk" "SdkSmokeTest" -Variant "-musl" -Rid "linux-musl-x64" -ExpectedError "NAOTLLVM031"
}
# The applications for 32-bit ARM use the MSBuild SDK, which links them with Zig.
elseif ($Test -eq "runtime-async-test" -and $IsArm32)
{
    Test-Application "runtime-async-test" "RuntimeAsyncTest" -MSBuildSdk
}
elseif ($IsArm32)
{
    Test-Application "smoke-test" "SmokeTest" -MSBuildSdk
    Test-Application "smoke-test-json" "SmokeTestJson" -MSBuildSdk
}
elseif ($Test -eq "runtime-async-test")
{
    Test-Application "runtime-async-test" "RuntimeAsyncTest" -Dehydrated $IsNative
}
elseif ($Test -eq "wasi-p3-threads-test")
{
    $ThreadsArgs = "-W", "component-model-threading=y", "-W", "timeout=60s"
    Test-Application "smoke-test-wasi-p3-threads" "WasiPreview3Threads" -WasiArgs $ThreadsArgs -WasiPreview3 -EhModel "wasm"
    Test-Application "smoke-test-wasi-p3-threads" "WasiPreview3Threads" -Variant "-emulated" -PublishArgs "-p:WasmEnableExceptionHandling=false" -WasiArgs $ThreadsArgs -WasiPreview3 -EhModel "emulated"
    Test-Application "smoke-test-wasi-p3-threads" "WasiPreview3Threads" -Variant "-lto" -PublishArgs "-p:IlcLlvmLto=thin" -WasiArgs $ThreadsArgs -WasiPreview3
    Test-Application "smoke-test-wasi-p3-threads" "WasiPreview3Threads" -Variant "-msbuild-sdk" -WasiArgs $ThreadsArgs -WasiPreview3 -MSBuildSdk
    # The scripts that start wasmtime look at this.
    $env:WASMTIME_THREADS = "1"
    # HttpClient and sockets. The script starts the server and wasmtime.
    Test-Application "smoke-test-wasi-p3-http" "WasiPreview3Http" "smoke-test-wasi-p3-http/run.mjs" -PublishArgs "-p:WasmEnableThreads=true"
    Test-WasiAsyncExports -Threads
    Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-wasmtime-p3.mjs" -Variant "-serve" -PublishArgs @("-p:WasiAspNetCoreServer=true", "-p:WasiVersion=p3", "-p:WasmEnableThreads=true", "-p:InvariantGlobalization=true")
}
else
{
    # LLVM only for WebAssembly, and the compiler or the runtime of .NET for the other targets.
    $NotWasm = "Condition=`"!`$(RuntimeIdentifier.EndsWith('-wasm'))`""
    Test-WithoutTools {
        # The MSBuild SDKs, with the projects of the docs, which have no settings.
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest"
        if ($TargetOS -eq "wasi")
        {
            Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -PublishArgs "-p:WasiVersion=p1"
        }
        Test-Sdk "smoke-test-sdk-web" "SdkWebSmokeTest"
        Test-Sdk "smoke-test-sdk-web" "SdkWebSmokeTest" -Added -Properties "<DefineConstants>`$(DefineConstants);TEMPLATE_BUILDER</DefineConstants>"
        if (!$IsNative)
        {
            # Without a server in the program, in place of Kestrel, and with "app.Run()".
            Test-Sdk "smoke-test-sdk-web" "SdkWebSmokeTest" -Added -Properties "<DefineConstants>`$(DefineConstants);TEMPLATE</DefineConstants>"
            # The console logger, without the thread that the original one starts.
            Test-Sdk "smoke-test-sdk-web" "SdkWebSmokeTest" -Added -Properties "<DefineConstants>`$(DefineConstants);TEMPLATE_AOT</DefineConstants>" `
                -ExpectedOutput 'Simple\[0\] simple console', '"Message":"json console"', 'slim SdkWebSmokeTest', 'Request starting HTTP'
        }
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -Added -Properties "<NativeCodeGen $NotWasm>ryujit</NativeCodeGen>" -Compiler ($IsNative ? "ryujit" : "llvm")
    }
    if ($IsNative)
    {
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -PublishArgs "-p:IlcLlvmClang=no-such-clang" -ExpectedError "NAOTLLVM019"
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -Added
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -Added -Properties "<PublishAot $NotWasm>false</PublishAot>" -Compiler "none"
    }
    if (!$IsNative)
    {
        Test-Sdk "smoke-test-sdk" "SdkSmokeTest" -PublishArgs "-p:TargetFramework=net10.0" -ExpectedError "NAOTLLVM012"
    }

    if (!$IsNative)
    {
        # PublishAot on WebAssembly, set up as docs/using-nativeaot/compiling.md describes.
        Test-Application "smoke-test-publishaot" "PublishAotSmokeTest"
    }
    # Native LLVM targets dehydrate data like regular NativeAOT: on Windows only when the project asks for it, which this one does.
    Test-Application "smoke-test" "SmokeTest" -Dehydrated $IsNative
    if ($TargetOS -eq "wasi")
    {
        Test-AsyncStdin (Join-Path $WorkDir "publish" "smoke-test" "SmokeTest.wasm")
    }
    if ($TargetOS -eq "browser")
    {
        # WasmEnableExceptionHandling=false selects the C++ exception model of Emscripten instead of the default, WebAssembly exceptions.
        Test-Application "smoke-test" "SmokeTest" -Variant "-cpp-eh" -PublishArgs "-p:WasmEnableExceptionHandling=false" -EhModel "cpp"
    }
    elseif ($TargetOS -eq "wasi")
    {
        # WASI preview 1 and 2 emulate exceptions by default; WasmEnableExceptionHandling=true selects WebAssembly exceptions.
        Test-Application "smoke-test" "SmokeTest" -Variant "-wasm-eh" -PublishArgs "-p:WasmEnableExceptionHandling=true" -EhModel "wasm"
        # WasiVersion=p1 makes a WASI preview 1 core module. Node.js only implements preview 1, so it runs nothing else.
        Test-Application "smoke-test" "SmokeTest" "run-wasi-preview1.mjs" -Variant "-p1" -PublishArgs "-p:WasiVersion=p1"
        # WasiVersion=p3 runs the event loop on WASI preview 3, and uses WebAssembly exceptions by default. It needs wasmtime 47
        # or later (install-wasmtime.ps1 -Preview3), which runs them without a flag.
        Test-Application "smoke-test" "SmokeTest" -Variant "-p3" -PublishArgs "-p:WasiVersion=p3" -EhModel "wasm" -WasiPreview3
        Test-Application "smoke-test-wasi-p3" "WasiPreview3SmokeTest" -EhModel "wasm" -WasiPreview3
        # The same application keeping all of CoreLib. The runtime tests do this for preview 2 (HelloWasm/KeepAllOfCoreLib).
        Test-Application "smoke-test-wasi-p3" "WasiPreview3SmokeTest" -Variant "-keep-all" -PublishArgs "-p:KeepAllOfCoreLib=true" -EhModel "wasm" -WasiPreview3
        # The same application with emulated exceptions, reading its standard input while a timer fires.
        Test-Application "smoke-test-wasi-p3" "WasiPreview3SmokeTest" "smoke-test-wasi-p3/run-stdin.mjs" -Variant "-stdin" -PublishArgs "-p:WasmEnableExceptionHandling=false" -EhModel "emulated"
        Test-WasiAsyncExports
        Test-WasiStreams
        # HttpClient on wasi:http 0.3. The script starts the server and wasmtime.
        Test-Application "smoke-test-wasi-p3-http" "WasiPreview3Http" "smoke-test-wasi-p3-http/run.mjs"
        # Preview 3 builds with WASI SDK 35 (install-wasi-sdk.ps1 -Preview3) by default, and preview 1 and 2 with the pinned
        # version. Each also builds with the other one.
        Test-Application "smoke-test" "SmokeTest" "run-wasi-preview1.mjs" -Variant "-p1-sdk35" -PublishArgs "-p:WasiVersion=p1", "-p:IlcWasiSdkVersion=35"
        Test-Application "smoke-test" "SmokeTest" -Variant "-sdk35" -PublishArgs "-p:IlcWasiSdkVersion=35"
        Test-Application "smoke-test-wasi-p3" "WasiPreview3SmokeTest" -Variant "-sdk33" -PublishArgs "-p:IlcWasiSdkVersion=33" -WasiPreview3
    }
    if ($TargetOS -eq "wasi")
    {
        & (Join-Path $PSScriptRoot "test-wasi-sdk-download.ps1") -PackagePath (Join-Path $env:NUGET_PACKAGES "microsoft.dotnet.ilcompiler.llvm" $PackageVersion.ToLowerInvariant()) `
            -WorkDir (Join-Path $WorkDir "wasi-sdk-download") -Dotnet $Dotnet
    }
    if (!$IsNative -and $AppConfig -eq "Release")
    {
        # Publish each mode from scratch so the test exercises the linked runtime callback table.
        foreach ($Mode in "full", "thin")
        {
            Test-Application "smoke-test" "SmokeTest" -Variant "-$Mode" -PublishArgs "-p:IlcLlvmLto=$Mode"
        }
    }
    # The package Microsoft.DotNet.ILCompiler.LLVM.Wasi. A component which imports an interface that the host does not
    # offer does not start, so each run also checks that the parts the application does not use are not imported.
    if ($TargetOS -eq "wasi")
    {
        Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-config" -PublishArgs "-p:Part=Config" -WasiArgs @("-S", "config", "-S", "config-var=Key=Value", "-S", "config-var=Section__Name=a b=c")
        Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-keyvalue" -PublishArgs "-p:Part=KeyValue" -WasiArgs @("-S", "keyvalue")
        Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-none" -PublishArgs "-p:Part=None"
        Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-wit" -PublishArgs "-p:Part=Wit" -WasiArgs @("--env", "KEY=a value")
        # The host offers preview 3 as well, so look at the imports: the application calls WasiAsync, which must not bring them.
        if (Select-String -Path "$WorkDir/publish/smoke-test-wasi-extensions-none/SmokeTestWasiExtensions.wasm" -Pattern "@0\.3\.0" -Encoding latin1 -Quiet)
        {
            Write-Error "An application for WASI preview 2 that references WasiAsync imports preview 3 interfaces"
        }
    }
    else
    {
        # Referencing the package must not break other platforms, where its calls throw PlatformNotSupportedException.
        Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-unsupported" -PublishArgs "-p:Part=Unsupported" -Dehydrated $DehydratesByDefault
    }
    # The reflection-based JSON resolver with TrimUnusedJsonConverters.
    Test-Application "smoke-test-json" "SmokeTestJson" -Dehydrated $DehydratesByDefault
    # Server-side rendering of Razor components to HTML (HtmlRenderer), without a web server.
    Test-Application "smoke-test-ssr" "SsrSmokeTest" -Dehydrated $DehydratesByDefault
    if (!$IsNative)
    {
        # A WebApplication with MapRazorComponents on a server that takes the requests in process instead of listening.
        Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" -WasiArgs @("--dir", "${WorkDir}::/")
    }
    if ($TargetOS -eq "wasi")
    {
        # The same application on the server of the WASI host (WasiAspNetCoreServer), in "wasmtime serve".
        Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-wasmtime.mjs" -Variant "-serve" -PublishArgs "-p:WasiAspNetCoreServer=true"
        # On WASI preview 3, one instance handles requests at the same time.
        Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-wasmtime-p3.mjs" -Variant "-serve-p3" -PublishArgs @("-p:WasiAspNetCoreServer=true", "-p:WasiVersion=p3")
    }
    Test-RenamedProperties @() "" ""
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Speed") "--Ot" "'Speed' is used"
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Size") "--Os" "'Size' is used"
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Speed", "-p:OptimizationPreference=Size") "--Os" "'Size' is used instead of 'Speed'"
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Speed", "-p:OptimizationPreference=Speed") "--Ot" ""
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Fast") "" "'Fast' has no effect"
    Test-RenamedProperties @("-p:IlcOptimizationPreference=Speed", "-p:NoWarn=NAOTLLVM001") "--Ot" ""
    Test-RenamedProperties @("-p:IlcGenerateStackTraceData=false", "-p:IlcDisableReflection=true") "" "'StackTraceSupport'.*'IlcDisableReflection' no longer exists"
    Test-RenamedProperties @("-p:InvariantGlobalization=false", "-p:IlcInvariantGlobalization=true") "" "'InvariantGlobalization'"
    if ($IsNative)
    {
        # Optimizing for size turns on dehydration on Windows too.
        Test-Application "smoke-test-json" "SmokeTestJson" -Dehydrated $true -PublishArgs "-p:OptimizationPreference=Size"
    }
    if ($TargetOS -eq "browser" -or $TargetOS -eq "wasi")
    {
        # A shared library has the "lib" prefix unless UseNativeLibPrefix says otherwise, with its companion files.
        $Companion = $TargetOS -eq "browser" ? @("js", "wasm") : @("wasm")
        Test-PublishedFiles "smoke-test" "SmokeTest" @("-p:OutputType=Library", "-p:NativeLib=Shared") ($Companion | ForEach-Object { "libSmokeTest.$_" })
        Test-PublishedFiles "smoke-test" "SmokeTest" @("-p:OutputType=Library", "-p:NativeLib=Shared", "-p:UseNativeLibPrefix=false") ($Companion | ForEach-Object { "SmokeTest.$_" })
        # The response files of the linker are passed by path, which may have spaces.
        Test-PublishedFiles "smoke-test" "SmokeTest" @("-p:NativeIntermediateOutputPath=obj/with space/native/") ($TargetOS -eq "browser" ? @("SmokeTest.js", "SmokeTest.wasm") : @("SmokeTest.wasm"))
    }
    if ($TargetOS -eq "browser")
    {
        # Check the final module because a native archive can introduce SIMD even when ILC emits scalar code.
        Test-Application "smoke-test-js" "JsSmokeTest" "main.mjs" -Variant "-scalar" -PublishArgs @("-p:WasmEnableSIMD=false", "-p:WasmGCMarkSweep=true")
        $SdkRoot = (Test-Path "$env:EMSDK/upstream/emscripten") ? "$env:EMSDK/upstream" : $env:EMSDK
        $Module = Join-Path $WorkDir "publish" "smoke-test-js-scalar" "dotnet.native.wasm"
        $Features = & (Join-Path $SdkRoot "bin" "wasm-opt$($IsWindows ? '.exe' : '')") $Module --print-features
        if ($LastExitCode -ne 0 -or $Features -match 'simd')
        {
            Write-Error "Expected a SIMD-free browser module with WasmEnableSIMD=false"
        }

        # The same application in a headless Chrome, whose APIs are stricter about the memory of the module than Node's.
        Test-Application "smoke-test" "SmokeTest" "run-in-browser.mjs"
        # Blocking waits that return to the event loop through JSPI (WasmEnableJspi).
        Test-Application "smoke-test-jspi" "SmokeTestJspi" "run-jspi.mjs"
        Test-Application "smoke-test-jspi" "SmokeTestJspi" "run-in-browser.mjs"
        # The JS interop, with the application started by the JS runtime of the packages.
        Test-Application "smoke-test-js" "JsSmokeTest" "main.mjs"
        Test-Application "smoke-test-js" "JsSmokeTest" "run-in-browser.mjs"
        # The same, with blocking waits in Main that return to the event loop through JSPI.
        Test-Application "smoke-test-js-jspi" "JsSmokeTestJspi" "main.mjs"
        # The ASP.NET Core application of smoke-test-aspnet-ssr on the server of the JS host (UseJSHostServer), in Node.js.
        Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-node.mjs" -Variant "-js" -PublishArgs "-p:DotNetJsApi=true"
        # Interactive server components: Blazor circuits over the SignalR hub, served from Node.js, driven in a headless Chrome.
        Test-Application "smoke-test-blazor-server" "BlazorServerSmokeTest" "run-in-browser.mjs"
        # A request handler on Cloudflare Workers, in workerd ("npm install workerd"). A local run skips it without workerd.
        if ($env:WORKERD -or (Get-Command workerd -ErrorAction SilentlyContinue))
        {
            Test-Application "smoke-test-workers" "WorkersSmokeTest" "run-in-workerd.mjs"
            if ($AppConfig -eq "Release")
            {
                # A default publish of a Workers app optimizes the module with wasm-opt (the linker then keeps the relocations
                # for it) and publishes no native debug info, which a Worker cannot use and must not upload.
                $WorkersPublishDir = Join-Path $WorkDir "publish" "smoke-test-workers"
                if (Test-Path (Join-Path $WorkersPublishDir "dotnet.native.debug.wasm"))
                {
                    Write-Error "A default publish of a Cloudflare Workers application published dotnet.native.debug.wasm"
                }
                $LinkResponseFile = Get-ChildItem (Join-Path $WorkDir "smoke-test-workers" "obj") -Recurse -Filter "link.rsp" -File | Select-Object -First 1
                if (!$LinkResponseFile -or !($LinkResponseFile | Select-String -SimpleMatch -Quiet "-Wl,--emit-relocs"))
                {
                    Write-Error "A default publish of a Cloudflare Workers application did not run wasm-opt (WasmOptimizeModule)"
                }
                # The configuration the build writes for Wrangler and workerd, next to the published files.
                foreach ($File in "wrangler.jsonc", "workerd.capnp")
                {
                    if (!(Test-Path (Join-Path $WorkersPublishDir $File)))
                    {
                        Write-Error "Publishing a Cloudflare Workers application did not produce $File"
                    }
                }
            }
            # The ASP.NET Core application on the server of the JS host, in a Worker.
            Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-workerd.mjs" -Variant "-workers" -PublishArgs @("-p:DotNetJsApi=true", "-p:WasmCloudflareWorkers=true")
            # The same with culture data: the ICU data is a "Data" module of the Worker, one file with all cultures.
            Test-Application "smoke-test-workers" "WorkersSmokeTest" "run-in-workerd.mjs" -Variant "-icu" -PublishArgs "-p:InvariantGlobalization=false"
            $IcuFiles = Get-ChildItem (Join-Path $WorkDir "publish" "smoke-test-workers-icu") -Filter "icudt*" | ForEach-Object Name
            if ("$IcuFiles" -ne "icudt.dat")
            {
                Write-Error "Publishing a Cloudflare Workers application with culture data published '$IcuFiles' instead of icudt.dat"
            }
        }
        elseif ($env:GITHUB_ACTIONS)
        {
            Write-Error "Cannot test Cloudflare Workers: workerd is not on the path and WORKERD is not set (install-workerd.ps1)"
        }
        else
        {
            Write-Host "Not testing Cloudflare Workers: workerd is not on the path and WORKERD is not set"
        }
        # A Blazor application, driven in a headless Chrome.
        Test-Application "smoke-test-blazor" "BlazorSmokeTest" "run-in-browser.mjs"
        # The client project of a Blazor Web App, with the server prerendering it.
        Test-BlazorWebApp
    }
    # Some of the applications above with the MSBuild SDKs. Last, because they use files of the others.
    if ($TargetOS -eq "wasi")
    {
        Test-WithoutTools {
            Test-Application "smoke-test" "SmokeTest" -Variant "-msbuild-sdk" -MSBuildSdk
            Test-Application "smoke-test-wasi-p3-http" "WasiPreview3Http" "smoke-test-wasi-p3-http/run.mjs" -Variant "-msbuild-sdk" -MSBuildSdk
            Test-Application "smoke-test-wasi-extensions" "SmokeTestWasiExtensions" -Variant "-wit-msbuild-sdk" -PublishArgs "-p:Part=Wit" -WasiArgs @("--env", "KEY=a value") -MSBuildSdk
            Test-Application "smoke-test-aspnet-ssr" "AspNetSsrSmokeTest" "run-in-wasmtime.mjs" -Variant "-serve-msbuild-sdk" -PublishArgs "-p:WasiAspNetCoreServer=true" -MSBuildSdk
        }
    }
    elseif ($TargetOS -eq "browser")
    {
        Test-WithoutTools {
            Test-Application "smoke-test-js" "JsSmokeTest" "main.mjs" -Variant "-msbuild-sdk" -MSBuildSdk
            Test-Application "smoke-test-blazor" "BlazorSmokeTest" "run-in-browser.mjs" -Variant "-msbuild-sdk" -MSBuildSdk
        }
    }
}

# The exit code of the application must not become the exit code of the script.
exit 0
