# Publishes and runs the sync-over-async prototypes against the NativeAOT-LLVM packages of the build:
# - sync-over-async: a synchronous deflate stream over the host's CompressionStream, with JSPI or Asyncify,
#   next to zlib (DeflateStream), with the size of each module;
# - threads-roundtrip: the cost of the mechanism a threaded build uses for JS interop from other threads,
#   which Emscripten proxies to the main thread while the caller waits (plain C, built with emcc).
# The "RESULT" lines of each run and the module sizes go to prototypes.csv. See README.md.
[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$Config = "Release",
    [string]$PackagesPath = $null,
    [string]$WorkRoot = $null,
    [string[]]$Variants = @("jspi-both", "jspi-host", "asyncify-host", "native", "none", "threads"),
    # Runs in Node, and also in a headless Chrome for the variants that need a browser engine feature.
    [string]$ChromePath = $null,
    [switch]$NoPublish
)
$ErrorActionPreference = "Stop"

$Prototypes = [ordered]@{
    "jspi-both"     = @{ App = "sync-over-async"; Args = @("-p:HostAsyncMode=jspi", "-p:Compression=both") }
    "jspi-host"     = @{ App = "sync-over-async"; Args = @("-p:HostAsyncMode=jspi", "-p:Compression=host") }
    "asyncify-host" = @{ App = "sync-over-async"; Args = @("-p:HostAsyncMode=asyncify", "-p:Compression=host") }
    "native"        = @{ App = "sync-over-async"; Args = @("-p:Compression=native") }
    "none"          = @{ App = "sync-over-async"; Args = @("-p:Compression=none") }
    "threads"       = @{ App = "threads-roundtrip" }
}

$RepoRoot = [IO.Path]::GetFullPath("../../../..", $PSScriptRoot)
if (!$PackagesPath) { $PackagesPath = Join-Path $RepoRoot "artifacts" "packages" $Config "Shipping" }
$PackagesPath = (Resolve-Path $PackagesPath).Path
if (!$WorkRoot) { $WorkRoot = Join-Path $RepoRoot "artifacts" "naot-llvm-browser-size" }

$IlcPackage = Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -match "^Microsoft\.DotNet\.ILCompiler\.LLVM\.\d" -and $_.Name -notlike "*.symbols.nupkg" } | Select-Object -First 1
$PackageVersion = $IlcPackage.BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)
$Dotnet = Join-Path $RepoRoot ($IsWindows ? "dotnet.cmd" : "dotnet.sh")
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
$Node = $env:NODEJS_EXECUTABLE ? $env:NODEJS_EXECUTABLE : "node"

$Rows = @()
foreach ($Variant in $Variants)
{
    $Prototype = $Prototypes[$Variant]
    if ($Prototype.App -eq "threads-roundtrip")
    {
        $WorkDir = Join-Path $WorkRoot "prototype-$Variant"
        New-Item -ItemType Directory -Force $WorkDir | Out-Null
        $Emcc = Get-ChildItem (Join-Path $env:EMSDK "upstream" "emscripten"), (Join-Path $env:EMSDK "emscripten") -Filter "emcc*" -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in ".exe", ".bat", "" } | Select-Object -First 1 -ExpandProperty FullName
        & $Emcc -O2 -pthread -sPTHREAD_POOL_SIZE=1 -sEXIT_RUNTIME=1 "-sEXPORTED_FUNCTIONS=_main,_emscripten_proxy_finish" `
            (Join-Path $PSScriptRoot "threads-roundtrip" "roundtrip.c") -o (Join-Path $WorkDir "roundtrip.html")
        # Node does not run the worker before Main's runtime is kept alive, so this runs in Chrome only.
        $Output = & $Node (Join-Path $PSScriptRoot "run-in-chrome.mjs") $WorkDir "roundtrip.html" 2>&1 | ForEach-Object { "$_" }
        $Output | Write-Host
        foreach ($Line in @($Output | Where-Object { $_ -like "RESULT *" }))
        {
            $Row = [ordered]@{ variant = $Variant; host = "chrome"; exit = $LastExitCode }
            foreach ($Match in [regex]::Matches($Line, '(\w+)=("[^"]*"|\S+)')) { $Row[$Match.Groups[1].Value] = $Match.Groups[2].Value.Trim('"') }
            $Rows += [pscustomobject]$Row
        }
        continue
    }
    $ProjectName = "SyncOverAsync"
    $WorkDir = Join-Path $WorkRoot "prototype-$Variant"
    $AppDir = Join-Path $WorkDir "app"
    $PublishDir = Join-Path $WorkDir "publish"

    if (!$NoPublish)
    {
        if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
        New-Item -ItemType Directory -Force $AppDir | Out-Null
        foreach ($File in "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props") { "<Project />" > (Join-Path $WorkDir $File) }
        @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config><add key="globalPackagesFolder" value="packages" /></config>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="$PackagesPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
"@ > (Join-Path $WorkDir "NuGet.config")
        Copy-Item -Recurse (Join-Path $PSScriptRoot $Prototype.App "*") $AppDir
        Push-Location $AppDir
        try
        {
            & $Dotnet publish "$ProjectName.csproj" -r browser-wasm -c Release -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" `
                "-p:NativeDebugSymbols=false" @($Prototype.Args) | Out-File (Join-Path $WorkDir "publish.log")
            if ($LastExitCode -ne 0)
            {
                Get-Content (Join-Path $WorkDir "publish.log") | Select-String "error" | Select-Object -First 10 | Write-Host
                Write-Warning "Publishing '$Variant' failed"
                $Rows += [pscustomobject]@{ variant = $Variant; error = "publish failed" }
                continue
            }
        }
        finally
        {
            Pop-Location
        }
    }

    $Wasm = Get-Item (Join-Path $PublishDir "$ProjectName.wasm")
    $Brotli = & $Node -e "const z=require('zlib');const b=require('fs').readFileSync(process.argv[1]);console.log(z.brotliCompressSync(b,{params:{[z.constants.BROTLI_PARAM_QUALITY]:11}}).length)" $Wasm.FullName
    $Entry = Join-Path $PublishDir "$ProjectName.js"
    foreach ($HostName in @("node", "chrome"))
    {
    if ($HostName -eq "node")
    {
        # Node 24 has JSPI behind a flag.
        $Output = & $Node --experimental-wasm-jspi $Entry 2>&1 | ForEach-Object { "$_" }
    }
    else
    {
        $Output = & $Node (Join-Path $PSScriptRoot "run-in-chrome.mjs") $PublishDir "$ProjectName.html" 2>&1 | ForEach-Object { "$_" }
    }
    $ExitCode = $LastExitCode
    $Output | Write-Host
    $Results = @($Output | Where-Object { $_ -like "RESULT *" })
    if ($Results.Count -eq 0) { $Results = @("RESULT") }
    foreach ($Line in $Results)
    {
        $Row = [ordered]@{ variant = $Variant; wasm = $Wasm.Length; wasm_br = [int]$Brotli; host = $HostName; exit = $ExitCode }
        foreach ($Match in [regex]::Matches($Line, '(\w+)=("[^"]*"|\S+)'))
        {
            $Row[$Match.Groups[1].Value] = $Match.Groups[2].Value.Trim('"')
        }
        $Rows += [pscustomobject]$Row
    }
    }
}

$Columns = $Rows | ForEach-Object { $_.PSObject.Properties.Name } | Select-Object -Unique
$Rows | Select-Object $Columns | Format-Table -AutoSize | Out-String -Width 300 | Write-Host
$Rows | Select-Object $Columns | Export-Csv -NoTypeInformation (Join-Path $WorkRoot "prototypes.csv")
