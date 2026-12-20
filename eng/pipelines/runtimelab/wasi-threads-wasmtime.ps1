# TODO-LLVM: pins wasmtime for wasi-threads; remove once the current wasmtime supports WASI threads. See issue #411.
# NAOT-LLVM: threaded WASI (WasmEnableThreads) is a WASI preview 1 module that uses wasi-threads, which
# wasmtime enables with "-S threads=y". Wasmtime 46 is the last release with wasi-threads (36, a long-term
# support release, has it too); 47 removed it. Dot-source this file where a script runs threaded modules.
# The wasmtime that the threaded jobs install is in wasmtime-threads-version.txt, apart from the pin of
# the other jobs (src/mono/wasi/wasmtime-version.txt). See docs/using-nativeaot/wasi-threads.md.
$WasiThreadsMaxWasmtimeMajor = 46

# Fails with a clear message when the wasmtime cannot run wasi-threads modules.
function Assert-WasiThreadsWasmtime([string]$Wasmtime = "wasmtime")
{
    $VersionText = (& $Wasmtime --version) -join " "
    if ($VersionText -notmatch '^wasmtime (\d+)\.')
    {
        throw "Cannot read the version of '$Wasmtime' ('$VersionText')."
    }
    if ([int]$Matches[1] -gt $WasiThreadsMaxWasmtimeMajor)
    {
        throw "Threaded WASI needs wasi-threads, which wasmtime $($WasiThreadsMaxWasmtimeMajor + 1) and later do not have; '$Wasmtime' is $VersionText. Use wasmtime $WasiThreadsMaxWasmtimeMajor or older (install-wasmtime.ps1 -Threads installs the one that CI uses). See docs/using-nativeaot/wasi-threads.md."
    }
}
