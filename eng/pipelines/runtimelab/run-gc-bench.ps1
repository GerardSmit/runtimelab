# Runs the GC workloads in gc-bench/ against the NativeAOT-LLVM packages produced by the build and
# collects their results: the "RESULT" line each workload prints, plus the CPU time of the host
# process (wasmtime or node). Used to compare GC setups; see gc-bench/README.md.
[CmdletBinding(PositionalBinding=$false)]
param(
    [ValidateSet("browser","wasi")][string]$TargetOS = "wasi",
    [string]$Config = "Release",
    # Defaults to the packages produced by this repository's build.
    [string]$PackagesPath = $null,
    [string[]]$Workloads = @("alloc", "frag", "retention", "ui", "pins"),
    [int]$Scale = 1,
    [int]$Repeat = 3,
    # A name for this configuration, used in the output file name and the CSV.
    [string]$Label = "baseline",
    # Extra MSBuild arguments for the publish, e.g. "-p:GcStress=true".
    [string[]]$PublishArgs = @(),
    # Environment variables for the runs (WASI only), e.g. "DOTNET_GCgen0size=0x400000".
    [string[]]$Environment = @(),
    # Reuse the published application of an earlier run with the same label.
    [switch]$NoPublish,
    # "console" runs the workloads of gc-bench; "blazor" runs gc-bench-blazor in a headless Chrome
    # (browser only), once for startup ("startup" workload) and once with the grid page ("grid").
    # "workers" runs gc-bench-workers, a JSON API on Cloudflare Workers, in workerd ("WORKERD" or
    # workerd on the path); its "api" workload is the number of requests, 10000 by default.
    [ValidateSet("console","blazor","workers")][string]$App = "console",
    # WASI only: publish with "WasmEnableThreads" and run with threads and shared memory, against
    # packages built with "/p:WasmEnableThreads=true".
    [switch]$Threads
)
$ErrorActionPreference = "Stop"
$SourceName = @{ console = "gc-bench"; blazor = "gc-bench-blazor"; workers = "gc-bench-workers" }[$App]
$ProjectName = @{ console = "GcBench"; blazor = "GcBenchBlazor"; workers = "GcBenchWorkers" }[$App]
if ($App -eq "blazor")
{
    $TargetOS = "browser"
    if (!$PSBoundParameters.ContainsKey("Workloads")) { $Workloads = @("startup", "grid") }
}
if ($App -eq "workers")
{
    $TargetOS = "browser"
    if (!$PSBoundParameters.ContainsKey("Workloads")) { $Workloads = @("api") }
}

$RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
if (!$PackagesPath)
{
    $PackagesPath = Join-Path $RepoRoot "artifacts" "packages" $Config "Shipping"
}
$PackagesPath = (Resolve-Path $PackagesPath).Path

$IlcPackage = Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -notlike "*.symbols.nupkg" } | Select-Object -First 1
if (!$IlcPackage)
{
    Write-Error "Microsoft.DotNet.ILCompiler.LLVM package not found in '$PackagesPath'"
}
$PackageVersion = $IlcPackage.BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)

# Built outside of the repository's build infrastructure, like test-packages.ps1 does.
$WorkDir = Join-Path $RepoRoot "artifacts" "naot-llvm-gc-bench" $TargetOS "$App-$Label"
$AppDir = Join-Path $WorkDir "app"
$PublishDir = Join-Path $WorkDir "publish"
$Dotnet = Join-Path $RepoRoot ($IsWindows ? "dotnet.cmd" : "dotnet.sh")
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

if (!$NoPublish)
{
    if (Test-Path $WorkDir)
    {
        Remove-Item -Recurse -Force $WorkDir
    }
    New-Item -ItemType Directory -Force $AppDir | Out-Null
    "<Project />" > (Join-Path $WorkDir "Directory.Build.props")
    "<Project />" > (Join-Path $WorkDir "Directory.Build.targets")
    "<Project />" > (Join-Path $WorkDir "Directory.Packages.props")
    if ($Threads)
    {
        # The threaded runtime package keeps its files under "runtimes/multithread.wasi-wasm", where
        # the build integration does not look, so use an unpacked copy laid out like the regular one.
        $ThreadedPackage = Join-Path $PackagesPath "runtime.multithread.wasi-wasm.Microsoft.DotNet.ILCompiler.LLVM.$PackageVersion.nupkg"
        $ThreadedRuntime = Join-Path $WorkDir "threaded-runtime"
        Expand-Archive $ThreadedPackage $ThreadedRuntime
        Move-Item (Join-Path $ThreadedRuntime "runtimes" "multithread.wasi-wasm") (Join-Path $ThreadedRuntime "runtimes" "wasi-wasm")
        @"
<Project>
  <Target Name="UseThreadedRuntimePackage" AfterTargets="ImportRuntimeIlcPackageTarget">
    <PropertyGroup>
      <RuntimePackagePath>$ThreadedRuntime</RuntimePackagePath>
    </PropertyGroup>
  </Target>
</Project>
"@ > (Join-Path $WorkDir "Directory.Build.targets")
    }
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="packages" />
  </config>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="$PackagesPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
"@ > (Join-Path $WorkDir "NuGet.config")
    Copy-Item -Recurse (Join-Path $PSScriptRoot $SourceName "*") $AppDir

    Push-Location $AppDir
    try
    {
        & $Dotnet publish "$ProjectName.csproj" -r "$TargetOS-wasm" -c Release -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" @PublishArgs @($Threads ? "-p:WasmEnableThreads=true" : @())
        if ($LastExitCode -ne 0)
        {
            Write-Error "Publishing the GC workloads failed"
        }
    }
    finally
    {
        Pop-Location
    }

    if (($TargetOS -eq "wasi") -and ($App -eq "console"))
    {
        # Compile ahead of time so that the CPU time of a run does not include compiling the module.
        & wasmtime compile -W exceptions=y @($Threads ? @("-W", "threads=y,shared-memory=y") : @()) -o (Join-Path $PublishDir "GcBench.cwasm") (Join-Path $PublishDir "GcBench.wasm")
        if ($LastExitCode -ne 0)
        {
            Write-Error "wasmtime compile failed"
        }
    }
}

function Get-NodeExecutable
{
    if ($env:NODEJS_EXECUTABLE) { return $env:NODEJS_EXECUTABLE }
    if ($env:EMSDK)
    {
        $Node = Get-ChildItem (Join-Path $env:EMSDK "node") -Recurse -Include "node.exe","node" -File -ErrorAction SilentlyContinue |
            Select-Object -First 1 -ExpandProperty FullName
        if ($Node) { return $Node }
    }
    return "node"
}

$Results = @()
foreach ($Workload in $Workloads)
{
    for ($i = 0; $i -lt $Repeat; $i++)
    {
        if ($TargetOS -eq "wasi")
        {
            $FileName = (Get-Command wasmtime).Source
            $ArgList = @("run", "-W", "exceptions=y", "--allow-precompiled", "--env", "DOTNET_WASI_PRINT_EXIT_CODE=1")
            if ($Threads) { $ArgList += @("-W", "threads=y,shared-memory=y", "-S", "threads=y") }
            foreach ($Var in $Environment) { $ArgList += @("--env", $Var) }
            $ArgList += @((Join-Path $PublishDir "GcBench.cwasm"), $Workload, "$Scale")
        }
        elseif ($App -eq "blazor")
        {
            $FileName = Get-NodeExecutable
            $ArgList = @((Join-Path $PublishDir "measure-in-browser.mjs"))
            if ($Workload -eq "startup") { $ArgList += "--no-grid" }
        }
        elseif ($App -eq "workers")
        {
            $FileName = Get-NodeExecutable
            $ArgList = @((Join-Path $PublishDir "run-in-workerd.mjs"), "$(10000 * $Scale)")
        }
        else
        {
            $FileName = Get-NodeExecutable
            $ArgList = @((Join-Path $PublishDir "GcBench.js"), $Workload, "$Scale")
        }

        $StartInfo = [Diagnostics.ProcessStartInfo]::new($FileName)
        foreach ($Arg in $ArgList) { $StartInfo.ArgumentList.Add($Arg) }
        $StartInfo.RedirectStandardOutput = $true
        $StartInfo.RedirectStandardError = $true
        $StartInfo.UseShellExecute = $false
        $Stopwatch = [Diagnostics.Stopwatch]::StartNew()
        $Process = [Diagnostics.Process]::Start($StartInfo)
        $StdErrTask = $Process.StandardError.ReadToEndAsync()
        $Output = $Process.StandardOutput.ReadToEnd()
        $Process.WaitForExit()
        $Wall = $Stopwatch.Elapsed.TotalMilliseconds
        $Cpu = $Process.TotalProcessorTime.TotalMilliseconds
        $PeakWorkingSet = $Process.PeakWorkingSet64
        $StdErr = $StdErrTask.Result

        $Row = [ordered]@{ label = $Label; os = $TargetOS; run = $i; host_cpu_ms = [math]::Round($Cpu); host_wall_ms = [math]::Round($Wall); host_peak_ws_mb = [math]::Round($PeakWorkingSet / 1MB) }
        $ResultLine = ($Output -split "`n") | Where-Object { $_ -like "RESULT *" } | Select-Object -Last 1
        if (($App -eq "blazor") -and !$ResultLine -and ($Output -match "PASSED"))
        {
            $ResultLine = "RESULT workload=$Workload"
        }
        if (!$ResultLine)
        {
            Write-Warning "$Workload run $i failed (exit code $($Process.ExitCode)):`n$Output`n$StdErr"
            $Row["workload"] = $Workload
            $Row["error"] = "exit $($Process.ExitCode)"
        }
        else
        {
            foreach ($Pair in ($ResultLine.Trim().Substring("RESULT ".Length) -split " "))
            {
                $Key, $Value = $Pair -split "=", 2
                $Row[$Key] = $Value
            }
        }
        if ($App -ne "console")
        {
            $Row["workload"] = $Workload
        }
        # INFO lines of the workloads; STARTUP and MEMORY lines of the Blazor driver (prefixed by phase).
        foreach ($InfoLine in (($Output -split "`n") | Where-Object { $_ -match "^(INFO|STARTUP|MEMORY) " }))
        {
            $Kind, $Rest = $InfoLine.Trim() -split " ", 2
            $Prefix = $Kind -eq "STARTUP" ? "startup_" : ""
            foreach ($Pair in ($Rest -split " "))
            {
                $Key, $Value = $Pair -split "=", 2
                if ($Kind -eq "MEMORY" -and $Key -eq "phase") { $Prefix = "$($Value)_"; continue }
                $Row["$Prefix$Key"] = $Value
            }
        }
        Write-Host ("{0} {1} #{2}: cpu={3} ms, wall={4} ms, {5}" -f $Label, $Workload, $i, $Row.host_cpu_ms, $Row.host_wall_ms, $ResultLine)
        $Results += [pscustomobject]$Row
    }
}

$CsvPath = Join-Path $RepoRoot "artifacts" "naot-llvm-gc-bench" "$TargetOS-$App-$Label.csv"
# The workloads report different keys; the CSV has the columns of all of them.
$Columns = $Results | ForEach-Object { $_.PSObject.Properties.Name } | Select-Object -Unique
$Results | Select-Object $Columns | Export-Csv -NoTypeInformation $CsvPath
Write-Host "Results written to $CsvPath"
exit 0
