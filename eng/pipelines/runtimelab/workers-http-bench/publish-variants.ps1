# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Publishes the HTTP benchmark Worker once per variant from locally built packages and prints the raw and gzip size of
# the module and of the whole upload.
#   -Packages  the folder with the Microsoft.DotNet.ILCompiler.LLVM packages (artifacts/packages/Release/Shipping)
#   -Version   their version (for example 11.0.1-dev)
#   -Out       the folder to publish into: one subfolder per variant ("<Out>/<variant>/pub")
#   -Dotnet    the dotnet executable to publish with (default: dotnet)
#   -Variants  default | size | marksweep
param(
    [Parameter(Mandatory)] [string] $Packages,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Out,
    [string] $Dotnet = "dotnet",
    [string[]] $Variants = @("default", "size", "marksweep")
)

$ErrorActionPreference = "Stop"
$Source = $PSScriptRoot

# The size defaults of WasmCloudflareWorkers turned back off: time zones, the feature switches, wasm-opt and the
# GC layout. Invariant globalization stays on: a Worker cannot load ICU data yet (dotnet.workers.js gives the loader
# an empty module for every ".wasm" file, and the ICU data files are named that way), so a build with ICU does not start.
$Properties = @{
    default   = @("-p:InvariantTimezone=false", "-p:UseSystemResourceKeys=false",
                  "-p:DebuggerSupport=true", "-p:MetricsSupport=true", "-p:HttpActivityPropagationSupport=true",
                  "-p:NullabilityInfoContextSupport=true", "-p:XmlResolverIsNetworkingEnabledByDefault=true",
                  "-p:WasmOptimizeModule=false", "-p:WasmGCSegmentLayout=small")
    size      = @("-p:OptimizationPreference=Size")
    marksweep = @("-p:OptimizationPreference=Size", "-p:WasmGCMarkSweep=true")
}

function Get-GzipSize([string] $Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    $stream = [IO.MemoryStream]::new()
    $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionLevel]::SmallestSize)
    $gzip.Write($bytes, 0, $bytes.Length)
    $gzip.Dispose()
    return $stream.ToArray().Length
}

foreach ($Variant in $Variants) {
    $Work = Join-Path $Out $Variant
    if (Test-Path $Work) { Remove-Item -Recurse -Force $Work }
    New-Item -ItemType Directory $Work | Out-Null

    # An isolated copy, so that the repository's own build files and package sources do not apply.
    "<Project />" | Set-Content "$Work\Directory.Build.props"
    "<Project />" | Set-Content "$Work\Directory.Build.targets"
    "<Project />" | Set-Content "$Work\Directory.Packages.props"
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config><add key="globalPackagesFolder" value="packages" /></config>
  <packageSources><clear /><add key="local" value="$Packages" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
</configuration>
"@ | Set-Content "$Work\NuGet.config"
    $env:NUGET_PACKAGES = "$Work\packages"
    Copy-Item -Recurse $Source "$Work\app" -Exclude node_modules

    Push-Location "$Work\app"
    try {
        & $Dotnet publish HttpBench.csproj -r browser-wasm -c Release -o "$Work\pub" "-p:IlcLlvmPackageVersion=$Version" @($Properties[$Variant]) 2>&1 | Select-Object -Last 5
    }
    finally {
        Pop-Location
    }

    $Wasm = Get-Item "$Work\pub\dotnet.native.wasm"
    $Upload = Get-ChildItem "$Work\pub" -File | Where-Object { $_.Name -notin "workerd.capnp", "wrangler.toml", "payload.mjs" -and $_.Extension -notin ".pdb" }
    $Total = ($Upload | Measure-Object Length -Sum).Sum
    $TotalGzip = ($Upload | ForEach-Object { Get-GzipSize $_.FullName } | Measure-Object -Sum).Sum
    "{0}: module {1:N0} KiB raw / {2:N0} KiB gzip; upload {3:N0} KiB raw / {4:N0} KiB gzip" -f $Variant, ($Wasm.Length / 1KB), ((Get-GzipSize $Wasm.FullName) / 1KB), ($Total / 1KB), ($TotalGzip / 1KB)
}
