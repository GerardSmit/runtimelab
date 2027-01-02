# Calls the async exports of the component of smoke-test-wasi-p3-exports in wasmtime. -Threads is for WasmEnableThreads.
[CmdletBinding(PositionalBinding=$false)]
param([Parameter(Mandatory)][string]$Component, [string]$Wasmtime = "wasmtime", [switch]$Threads)
$ErrorActionPreference = "Stop"
$ThreadsArgs = @($Threads ? @("-W", "component-model-threading=y") : @())

function Test-Export([string]$Call, [string]$Expected)
{
    $Output = & $Wasmtime run @ThreadsArgs -W timeout=30s -S http --invoke $Call $Component 2>&1 | ForEach-Object { "$_" }
    if ($LastExitCode -ne 0 -or "$Output" -ne $Expected)
    {
        $Output | Write-Host
        throw "$Call failed (exit code $LastExitCode, expected '$Expected')"
    }
    Write-Host "${Call}: $Output"
}

Test-Export "add-later(2, 3)" "5"
Test-Export "wait-in-async-export()" "42"
Test-Export "wait-in-sync-export()" "true"

# Two requests at the same time in one instance. They wait for each other, and wasmtime gives a request that
# comes in while an instance handles another one to that instance.
$Listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$Listener.Start()
$Port = $Listener.LocalEndpoint.Port
$Listener.Stop()
$Log = [IO.Path]::GetTempFileName()
$Server = Start-Process $Wasmtime -ArgumentList (@("serve") + $ThreadsArgs + @("-S", "cli", "--addr", "127.0.0.1:$Port", "`"$Component`"")) -PassThru -NoNewWindow -RedirectStandardError $Log
$Client = [Net.Http.HttpClient]::new()
try
{
    for ($i = 0; $i -lt 100 -and !((Get-Content $Log -Raw) -match "Serving"); $i++)
    {
        if ($Server.HasExited) { throw "wasmtime serve ended with exit code $($Server.ExitCode)" }
        Start-Sleep -Milliseconds 200
    }
    $Client.Timeout = [TimeSpan]::FromSeconds(30)
    $Requests = 1..2 | ForEach-Object { $Client.GetStringAsync("http://127.0.0.1:$Port/meet"); Start-Sleep -Seconds 1 }
    [Threading.Tasks.Task]::WaitAll($Requests)
    $Responses = ($Requests | ForEach-Object Result | Sort-Object) -join ""
    Write-Host $Responses
    $Expected = (1..2 | ForEach-Object { $Number = $_; 0..2 | ForEach-Object { "Request $Number of 2, part $_`n" } }) -join ""
    if ($Responses -ne $Expected) { throw "The responses to two concurrent requests are wrong" }

    # Three requests in one instance, of which the first two end at the same time and fail. The third one must still end.
    $Requests = 1..3 | ForEach-Object { $Client.GetAsync("http://127.0.0.1:$Port/together"); Start-Sleep -Milliseconds 300 }
    if (!$Requests[2].Wait(10000)) { throw "A request hangs after two others ended at the same time" }
    $Text = $Requests[2].Result.Content.ReadAsStringAsync().Result
    if ($Text -ne "Third request, part 0`nThird request, part 1`nThird request, part 2`n") { throw "The response to the third request is wrong: $Text" }
    Write-Host "Requests that end together: OK"

    # Many requests, 12 at a time, that wait, block and stream their responses while others start and end.
    $Pending = [Collections.Generic.List[object]]::new()
    $Started = @{}
    $Failures = 0
    $Timeouts = 0
    for ($i = 0; $i -lt 300 -or $Pending.Count -gt 0; $i++)
    {
        if ($i -lt 300)
        {
            $Request = $Client.GetStringAsync("http://127.0.0.1:$Port/")
            $Pending.Add($Request)
            $Started[$Request.Id] = @{ Number = $i + 1; Time = [Diagnostics.Stopwatch]::StartNew() }
        }
        if ($i -ge 300 -or $Pending.Count -ge 12)
        {
            $Request = $Pending[[Threading.Tasks.Task]::WaitAny($Pending.ToArray())]
            [void]$Pending.Remove($Request)
            $Reason = $null
            if ($Request.IsCanceled) { $Timeouts++; $Reason = "it did not end in time" }
            elseif ($Request.IsFaulted) { $Failures++; $Reason = $Request.Exception.InnerException.ToString() }
            elseif ($Request.Result -notmatch '^Request (\d+) of \d+, part 0\nRequest \1 of \d+, part 1\nRequest \1 of \d+, part 2\n$')
            {
                $Failures++
                $Reason = "its response is wrong: $(ConvertTo-Json $Request.Result)"
            }
            if ($Reason) { Write-Host "Request $($Started[$Request.Id].Number) of 300 failed after $($Started[$Request.Id].Time.ElapsedMilliseconds) ms: $Reason" }
        }
    }
    if ($Failures + $Timeouts -ne 0) { throw "$Failures of 300 requests failed, and $Timeouts did not end in 30 seconds" }
    # An instance that fails takes its requests along, but wasmtime goes on with a new one.
    if ((Get-Content $Log -Raw) -match "worker failed") { throw "An instance of the component failed" }
    Write-Host "300 requests, 12 at a time: OK"
}
catch
{
    Get-Content $Log | Write-Host
    throw
}
finally
{
    $Client.Dispose()
    if (!$Server.HasExited) { $Server.Kill($true) }
    $Server.WaitForExit()
    Remove-Item $Log -ErrorAction SilentlyContinue
}
Write-Host "PASSED"
