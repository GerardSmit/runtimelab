# Selects the library tests of the NativeAOT-LLVM workflow (the job library-tests-linux) and writes them to
# $GITHUB_OUTPUT as "library-tests", the JSON matrix of that job.
#
# With -All these are all of them. Otherwise, -ChangedFiles names a file with the paths that a pull request changes, one
# per line, and only the tests for those run:
#   - src/libraries/<library>/: the tests whose project is in that library.
#   - A folder of Common that belongs to one library (see $CommonLibraryPaths): the tests of that library.
#   - Code that every library or test uses (see $SharedPaths): the entries marked "shared". They are a small set that
#     covers the base library, tasks, sockets, and a test project that compiles the product sources itself.
[CmdletBinding()]
param(
    [switch]$All,
    [string]$ChangedFiles
)
$ErrorActionPreference = 'Stop'

# The projects are relative to src/libraries. An entry can have several, separated by spaces.
$Tests = @(
    @{ name = 'System.Runtime.InteropServices.JavaScript.Tests'; target_os = 'browser'; engine = 'NodeJS'; project = 'System.Runtime.InteropServices.JavaScript/tests/System.Runtime.InteropServices.JavaScript.UnitTests/System.Runtime.InteropServices.JavaScript.Tests.csproj' }
    @{ name = 'System.Runtime.InteropServices.JavaScript.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Runtime.InteropServices.JavaScript/tests/System.Runtime.InteropServices.JavaScript.UnitTests/System.Runtime.InteropServices.JavaScript.Tests.csproj' }
    @{ name = 'System.Runtime.Tests'; target_os = 'browser'; engine = 'Chrome'; shared = $true; project = 'System.Runtime/tests/System.Runtime.Tests/System.Runtime.Tests.csproj' }
    @{ name = 'System.Runtime.Intrinsics.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Runtime.Intrinsics/tests/System.Runtime.Intrinsics.Tests.csproj' }
    @{ name = 'System.Linq.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Linq/tests/System.Linq.Tests.csproj' }
    @{ name = 'System.Collections.Specialized.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Collections.Specialized/tests/System.Collections.Specialized.Tests.csproj' }
    @{ name = 'System.Diagnostics.StackTrace.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Diagnostics.StackTrace/tests/System.Diagnostics.StackTrace.Tests.csproj' }
    # NAOT-LLVM: the managed AES of the WebAssembly targets.
    @{ name = 'System.Security.Cryptography.Aes.Tests'; target_os = 'browser'; engine = 'NodeJS'; project = 'System.Security.Cryptography/tests/AesTests/System.Security.Cryptography.Aes.Tests.csproj' }
    @{ name = 'System.Security.Cryptography.Aes.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Security.Cryptography/tests/AesTests/System.Security.Cryptography.Aes.Tests.csproj' }
    # NAOT-LLVM: the System.Net suites which need no server.
    @{ name = 'System.Net.Primitives.Functional.Tests'; target_os = 'browser'; engine = 'NodeJS'; project = 'System.Net.Primitives/tests/FunctionalTests/System.Net.Primitives.Functional.Tests.csproj' }
    @{ name = 'System.Net.Http.Unit.Tests'; target_os = 'browser'; engine = 'NodeJS'; project = 'System.Net.Http/tests/UnitTests/System.Net.Http.Unit.Tests.csproj' }
    @{ name = 'System.Net.Mail.Unit.Tests'; target_os = 'browser'; engine = 'NodeJS'; project = 'System.Net.Mail/tests/Unit/System.Net.Mail.Unit.Tests.csproj' }
    @{ name = 'System.Runtime.Tests'; target_os = 'wasi'; engine = 'wasmtime'; shared = $true; project = 'System.Runtime/tests/System.Runtime.Tests/System.Runtime.Tests.csproj' }
    @{ name = 'System.Collections.Specialized.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Collections.Specialized/tests/System.Collections.Specialized.Tests.csproj' }
    @{ name = 'System.Diagnostics.StackTrace.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Diagnostics.StackTrace/tests/System.Diagnostics.StackTrace.Tests.csproj' }
    @{ name = 'System.Buffers.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Runtime/tests/System.Buffers.Tests/System.Buffers.Tests.csproj' }
    @{ name = 'System.Globalization.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Runtime/tests/System.Globalization.Tests/System.Globalization.Tests.csproj' }
    @{ name = 'Invariant.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Runtime/tests/System.Globalization.Tests/Invariant/Invariant.Tests.csproj' }
    @{ name = 'Microsoft.XmlSerializer.Generator.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'Microsoft.XmlSerializer.Generator/tests/Microsoft.XmlSerializer.Generator.Tests.csproj' }
    @{ name = 'System.Collections.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Collections/tests/System.Collections.Tests.csproj' }
    @{ name = 'System.Memory.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Memory/tests/System.Memory.Tests.csproj' }
    @{ name = 'System.Runtime.Numerics.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Runtime.Numerics/tests/System.Runtime.Numerics.Tests.csproj' }
    @{ name = 'System.Text.Json.SourceGeneration.Roslyn4.4.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Text.Json/tests/System.Text.Json.SourceGeneration.Tests/System.Text.Json.SourceGeneration.Roslyn4.4.Tests.csproj' }
    @{ name = 'System.Threading.Tasks.Tests'; target_os = 'browser'; engine = 'Chrome'; project = 'System.Runtime/tests/System.Threading.Tasks.Tests/System.Threading.Tasks.Tests.csproj' }
    @{ name = 'System.Threading.Tasks.Tests'; target_os = 'wasi'; engine = 'wasmtime'; shared = $true; project = 'System.Runtime/tests/System.Threading.Tasks.Tests/System.Threading.Tasks.Tests.csproj' }
    # NAOT-LLVM: the event loop of WASI preview 3 (WasiVersion=p3). Short suites, so one job runs them all.
    @{ name = 'System.Threading.*Tests'; title = 'Tasks System.Threading and Dns tests'; target_os = 'wasi'; engine = 'wasmtime-p3'; project = 'System.Runtime/tests/System.Threading.Tasks.Tests/System.Threading.Tasks.Tests.csproj System.Runtime/tests/System.Threading.Timer.Tests/System.Threading.Timer.Tests.csproj System.Threading/tests/System.Threading.Tests.csproj System.Net.NameResolution/tests/FunctionalTests/System.Net.NameResolution.Functional.Tests.csproj' }
    # NAOT-LLVM: Socket on wasi:sockets (the preview 2 SocketPal.Wasi), with loopback endpoints only.
    @{ name = 'System.Net.Sockets.Tests'; target_os = 'wasi'; engine = 'wasmtime'; shared = $true; project = 'System.Net.Sockets/tests/FunctionalTests/System.Net.Sockets.Tests.csproj' }
    # NAOT-LLVM: the same suite with WasiVersion=p3, where TCP sockets are on wasi:sockets 0.3.
    @{ name = 'System.Net.Sockets.Tests'; target_os = 'wasi'; engine = 'wasmtime-p3'; project = 'System.Net.Sockets/tests/FunctionalTests/System.Net.Sockets.Tests.csproj' }
    # NAOT-LLVM: HttpClient on wasi:http (the preview 2 WasiHttpHandler), against the local echo server of xharness. The test project is the upstream one.
    @{ name = 'System.Net.Http.WasiHttpHandler.Functional.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Net.Http/tests/WasiHttpHandlerTests/System.Net.Http.WasiHttpHandler.Functional.Tests.csproj' }
    # NAOT-LLVM: Dns on wasi:sockets/ip-name-lookup (forward lookups through getaddrinfo), for localhost.
    @{ name = 'System.Net.NameResolution.Functional.Tests'; target_os = 'wasi'; engine = 'wasmtime'; project = 'System.Net.NameResolution/tests/FunctionalTests/System.Net.NameResolution.Functional.Tests.csproj' }
    @{ name = 'System.Net.NameResolution.Pal.Tests'; target_os = 'wasi'; engine = 'wasmtime'; shared = $true; project = 'System.Net.NameResolution/tests/PalTests/System.Net.NameResolution.Pal.Tests.csproj' }
)

$SharedPaths = '^(src/libraries/(Common|System\.Private\.CoreLib)/|src/libraries/[^/]+$|src/native/libs/|eng/testing/)'

# Only the tests of System.Net.Http compile these files. The other folders of Common count as shared.
$CommonLibraryPaths = @{ 'System.Net.Http' = '^src/libraries/Common/(src|tests)/System/Net/Http/' }

if (!$All -and !$ChangedFiles) { throw 'Pass -All or -ChangedFiles.' }

$LibraryChanges = @{}
$SharedChange = $null
if (!$All)
{
    foreach ($File in Get-Content $ChangedFiles)
    {
        if ($File -match '\.md$') { continue }
        $Owner = $CommonLibraryPaths.Keys | Where-Object { $File -match $CommonLibraryPaths[$_] } | Select-Object -First 1
        if ($Owner) { $LibraryChanges[$Owner] ??= $File }
        elseif ($File -match $SharedPaths) { $SharedChange ??= $File }
        elseif ($File -match '^src/libraries/([^/]+)/') { $LibraryChanges[$Matches[1]] ??= $File }
    }
}

$Matrix = @()
foreach ($Test in $Tests)
{
    $Library = $Test.project -split ' ' | ForEach-Object { ($_ -split '/')[0] } | Where-Object { $LibraryChanges.ContainsKey($_) } | Select-Object -First 1
    $Reason = $All ? 'the full set runs' :
        $Library ? "$($LibraryChanges[$Library]) changed" :
        $Test.shared -and $SharedChange ? "$SharedChange changed, which every library uses" : $null
    if (!$Reason) { continue }

    Write-Host "$($Test.title ?? $Test.name) on $($Test.engine), $($Test.target_os): $Reason"
    $Entry = [ordered]@{}
    foreach ($Key in 'name', 'title', 'target_os', 'engine', 'project')
    {
        if ($Test.ContainsKey($Key)) { $Entry[$Key] = $Test[$Key] }
    }
    $Matrix += $Entry
}

Write-Host "Selected $($Matrix.Count) of the $($Tests.Count) library tests."
$Output = "library-tests=$(ConvertTo-Json -InputObject $Matrix -Compress)"
if ($env:GITHUB_OUTPUT) { $Output >> $env:GITHUB_OUTPUT } else { $Output }
