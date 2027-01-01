# Runs the GC tests of src/tests/GC, built for WASI with
#   src\tests\build.cmd nativeaot Release wasm wasi tree GC [/p:IlcJitGcStress=true]
# (src/tests/build.sh on Linux) under wasmtime with extra GC settings (heap verification, a small gen0
# budget) and reports each test's result. The regular test scripts do not pass environment variables to
# the WASI module, which is why this script runs the modules itself. CI runs it from nativeaot-llvm.yml.
[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$TestRoot = $null,
    # A name for this run, used in the output file name.
    [string]$Label = "plain",
    # Environment variables for the tests, e.g. "DOTNET_HeapVerify=1".
    [string[]]$Environment = @(),
    # The slowest test takes up to 10 minutes on a slow CI machine.
    [int]$TimeoutSeconds = 1200,
    # Only run the tests whose path matches one of these patterns.
    [string[]]$Filter = @("*"),
    # Do not run the tests whose path matches one of these patterns. Name the issue that tracks each one.
    [string[]]$Exclude = @(),
    # The tests are built with /p:WasmEnableThreads=true: run them with wasi-threads.
    [switch]$Threads,
    # The tests are built for the browser target (src/tests/build.sh nativeaot Release wasm browser tree GC):
    # run them under Node.js instead of wasmtime.
    [ValidateSet("wasi", "browser")]
    [string]$Target = "wasi",
    # Exit with 1 if a test fails, for CI.
    [switch]$FailOnError
)
$ErrorActionPreference = "Stop"

$RepoRoot = [IO.Path]::GetFullPath("../../..", $PSScriptRoot)
if (!$TestRoot)
{
    $TestRoot = Join-Path $RepoRoot "artifacts" "tests" "coreclr" "$Target.wasm.Release" "GC"
}

$Browser = $Target -eq "browser"
# NAOT-LLVM: a browser test is a plain Emscripten program, <test root>/A/B/<name>/native/<name>.js next to its .wasm.
$Wasmtime = $Browser ? (Get-Command node).Source : (Get-Command wasmtime).Source
$ModuleFilter = $Browser ? "*.js" : "*.wasm"
if ($Threads)
{
    . $PSScriptRoot/wasi-threads-wasmtime.ps1
    Assert-WasiThreadsWasmtime $Wasmtime
}
function Test-PathPattern([string]$Path, [string[]]$Patterns)
{
    foreach ($Pattern in $Patterns) { if ($Path -like $Pattern) { return $true } }
    return $false
}
$Modules = Get-ChildItem $TestRoot -Recurse -Filter $ModuleFilter | Where-Object {
    $_.Directory.Name -eq "native" -and (!$Browser -or $_.Name -ne "main.js") -and (Test-PathPattern $_.FullName $Filter) -and !(Test-PathPattern $_.FullName $Exclude)
} | Sort-Object FullName
if (!$Modules) { throw "No test modules found in '$TestRoot' for the filter" }

$Results = @()
foreach ($Module in $Modules)
{
    $Name = [IO.Path]::GetRelativePath($TestRoot, $Module.FullName)
    $StartInfo = [Diagnostics.ProcessStartInfo]::new($Wasmtime)
    # A threaded build is a core module (WASI preview 1 with wasi-threads), which cannot use wasi-http.
    # NAOT-LLVM: wasmtime's timeout (epoch interruption) traps the threads it starts, so a threaded run has none;
    # the CI step has a time limit instead.
    $HostArgs = $Threads ? @("-W", "threads=y,shared-memory=y", "-S", "threads=y") : @("-W", "timeout=$($TimeoutSeconds)s", "-S", "http")
    if ($Browser)
    {
        $StartInfo.ArgumentList.Add("--stack_trace_limit=100")
        # Emscripten does not give a module the environment of Node.js, see below for how the runtime gets these.
        $ModuleVariables = @()
        foreach ($Var in $Environment)
        {
            $Pair = $Var -split "=", 2
            $StartInfo.Environment[$Pair[0]] = $Pair[1]
            $ModuleVariables += $Pair[0]
        }
    }
    else
    {
        foreach ($Arg in @("run", "-W", "exceptions=y") + $HostArgs + @("--dir", "$($Module.Directory.Parent.FullName)::/", "--env", "DOTNET_WASI_PRINT_EXIT_CODE=1"))
        {
            $StartInfo.ArgumentList.Add($Arg)
        }
        foreach ($Var in $Environment)
        {
            $StartInfo.ArgumentList.Add("--env")
            $StartInfo.ArgumentList.Add($Var)
        }
    }
    $ModuleArgument = $StartInfo.ArgumentList.Count
    $StartInfo.ArgumentList.Add($Module.FullName)
    # The arguments the test project asks for (CLRTestExecutionArguments), from its source project:
    # <test root>/A/B/<name>/native/<name>.wasm is built from src/tests/GC/A/B/<name>.csproj.
    $SourceDir = Join-Path $RepoRoot "src" "tests" "GC" ([IO.Path]::GetRelativePath($TestRoot, $Module.Directory.Parent.Parent.FullName))
    $Project = Join-Path $SourceDir "$($Module.BaseName).csproj"
    if (Test-Path $Project)
    {
        $ProjectText = Get-Content -Raw $Project
        # And the environment variables it sets (CLRTestEnvironmentVariable).
        foreach ($EnvMatch in [regex]::Matches($ProjectText, '<CLRTestEnvironmentVariable\s+Include="([^"]+)"\s+Value="([^"]*)"'))
        {
            if ($Browser)
            {
                $StartInfo.Environment[$EnvMatch.Groups[1].Value] = $EnvMatch.Groups[2].Value
                $ModuleVariables += $EnvMatch.Groups[1].Value
                continue
            }
            $StartInfo.ArgumentList.Insert($StartInfo.ArgumentList.Count - 1, "--env")
            $StartInfo.ArgumentList.Insert($StartInfo.ArgumentList.Count - 1, "$($EnvMatch.Groups[1].Value)=$($EnvMatch.Groups[2].Value)")
        }
        $ArgsMatch = [regex]::Match($ProjectText, '<CLRTestExecutionArguments>([^<]*)</CLRTestExecutionArguments>')
        if ($ArgsMatch.Success)
        {
            foreach ($TestArg in ($ArgsMatch.Groups[1].Value.Trim() -split '\s+' | Where-Object { $_ }))
            {
                $StartInfo.ArgumentList.Add($TestArg)
            }
        }
    }
    if ($Browser -and $ModuleVariables)
    {
        # Run a copy of the module's script that copies the variables into Emscripten's "ENV" before the runtime starts.
        # Its extension keeps it out of the modules of the next run.
        $Script = [IO.Path]::ChangeExtension($Module.FullName, "env.cjs")
        $Names = ($ModuleVariables | ForEach-Object { "'$_'" }) -join ","
        $Prefix = "var Module = { preRun: [() => { for (const name of [$Names]) ENV[name] = process.env[name]; }] };`n"
        [IO.File]::WriteAllText($Script, $Prefix + [IO.File]::ReadAllText($Module.FullName))
        $StartInfo.ArgumentList[$ModuleArgument] = $Script
    }
    $StartInfo.WorkingDirectory = $Module.Directory.Parent.FullName
    $StartInfo.RedirectStandardOutput = $true
    $StartInfo.RedirectStandardError = $true
    $StartInfo.UseShellExecute = $false

    $Stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $Process = [Diagnostics.Process]::Start($StartInfo)
    $StdErrTask = $Process.StandardError.ReadToEndAsync()
    $StdOutTask = $Process.StandardOutput.ReadToEndAsync()
    $TimedOut = $false
    if (!$Process.WaitForExit($TimeoutSeconds * 1000))
    {
        # NAOT-LLVM: Node.js has no timeout of its own (wasmtime has one above).
        $Process.Kill($true)
        $Process.WaitForExit()
        $TimedOut = $true
    }
    $Output = $StdOutTask.Result
    $StdErr = $StdErrTask.Result
    $Stopwatch.Stop()

    $ExitCode = $Process.ExitCode
    # The runtime prints the exit code to stderr.
    $Marker = [regex]::Matches($Output + "`n" + $StdErr, '(?m)^WASM EXIT (-?\d+)\s*$') | Select-Object -Last 1
    if ($Marker)
    {
        $ExitCode = [int]$Marker.Groups[1].Value
    }
    $Status = $ExitCode -eq 100 ? "PASS" : ($TimedOut -or $StdErr -match "wasm trap: interrupt" ? "TIMEOUT" : "FAIL")

    # The first line that says why it failed, for the summary.
    $Reason = ""
    if ($Status -ne "PASS")
    {
        $Reason = (($StdErr + "`n" + $Output) -split "`n" | Where-Object { $_ -notmatch "^WARNING" -and $_ -match "trap|Assert|Exception|fail|Fail|error|Error|corrupt|Corrupt|OutOfMemory" } | Select-Object -First 1)
        $Reason = "$Reason".Trim()
        if ($Reason.Length -gt 200) { $Reason = $Reason.Substring(0, 200) }
        $LogDir = Join-Path $RepoRoot "artifacts" "naot-llvm-gc-tests" $Label
        New-Item -ItemType Directory -Force $LogDir | Out-Null
        ($Output + "`n--- stderr ---`n" + $StdErr) | Out-File (Join-Path $LogDir (($Name -replace '[\\/]', '_') + ".log"))
    }

    Write-Host ("{0,-8} {1,7:F1}s {2} {3}" -f $Status, $Stopwatch.Elapsed.TotalSeconds, $Name, $Reason)
    $Results += [pscustomobject]@{ test = $Name; status = $Status; exit = $ExitCode; seconds = [math]::Round($Stopwatch.Elapsed.TotalSeconds, 1); reason = $Reason }
}

$CsvPath = Join-Path $RepoRoot "artifacts" "naot-llvm-gc-tests" "$Label.csv"
New-Item -ItemType Directory -Force (Split-Path $CsvPath) | Out-Null
$Results | Export-Csv -NoTypeInformation $CsvPath
$Summary = $Results | Group-Object status | ForEach-Object { "$($_.Name)=$($_.Count)" }
Write-Host "Summary ($Label): $($Summary -join ' ') of $($Results.Count); results in $CsvPath"
if ($FailOnError -and ($Results | Where-Object { $_.status -ne "PASS" }))
{
    exit 1
}
exit 0
