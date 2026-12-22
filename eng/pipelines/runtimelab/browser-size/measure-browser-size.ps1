# Publishes browser applications against the NativeAOT-LLVM packages of the build with a set of size levers,
# and writes the size of what a browser downloads (raw and brotli) plus a breakdown of "dotnet.native.wasm"
# by where its bytes come from. See README.md.
[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$Config = "Release",
    # Defaults to the packages produced by this repository's build.
    [string]$PackagesPath = $null,
    # "blazor" is the Blazor project template (the smoke test), "worker" a Workers-style request handler.
    [ValidateSet("blazor","worker")][string[]]$Apps = @("blazor", "worker"),
    # Names of levers from $Levers below; "baseline" is a default Release publish.
    [string[]]$Variants = @("baseline"),
    # Defaults to artifacts/naot-llvm-browser-size.
    [string]$WorkRoot = $null,
    # Only analyze an earlier publish of the same variants.
    [switch]$NoPublish
)
$ErrorActionPreference = "Stop"

# Each lever is a set of MSBuild arguments, plus optional post-processing of the linked module ("WasmOpt"),
# which is measured on a copy and does not change the published application. wasm-opt takes the features from
# the module's target_features section; "--all-features" would emit encodings that engines reject.
$Levers = [ordered]@{
    "baseline"     = @{ Args = @() }
    # The same application on the runtime of the .NET SDK, for reference.
    "upstream"     = @{ Args = @(); Upstream = $true }
    "nodebug"      = @{ Args = @("-p:NativeDebugSymbols=false", "-p:WasmOptimizeModule=false") }
    "size"         = @{ Args = @("-p:OptimizationPreference=Size") }
    "invariant"    = @{ Args = @("-p:InvariantGlobalization=true") }
    "switches"     = @{ Args = @("-p:UseSystemResourceKeys=true", "-p:EventSourceSupport=false", "-p:DebuggerSupport=false",
                                 "-p:MetricsSupport=false", "-p:HttpActivityPropagationSupport=false",
                                 "-p:NullabilityInfoContextSupport=false", "-p:XmlResolverIsNetworkingEnabledByDefault=false") }
    "invarianttz"  = @{ Args = @("-p:InvariantTimezone=true") }
    "nojsonreflection" = @{ Args = @("-p:JsonSerializerIsReflectionEnabledByDefault=false") }
    "nostacktrace" = @{ Args = @("-p:StackTraceSupport=false") }
    "noreflection" = @{ Args = @("-p:SizeIlcArgs=--reflectiondata:none") }
    # The defaults of a Cloudflare Workers application (WasmCloudflareWorkers).
    "workers"      = @{ Args = @("-p:InvariantGlobalization=true", "-p:InvariantTimezone=true",
                                 "-p:UseSystemResourceKeys=true", "-p:EventSourceSupport=false", "-p:DebuggerSupport=false",
                                 "-p:MetricsSupport=false", "-p:HttpActivityPropagationSupport=false",
                                 "-p:NullabilityInfoContextSupport=false", "-p:XmlResolverIsNetworkingEnabledByDefault=false") }
    "wasmopt"      = @{ Args = @("-p:NativeDebugSymbols=false", "-p:WasmOptimizeModule=false"); WasmOpt = @("-Oz") }
    "all"          = @{ Args = @("-p:WasmOptimizeModule=false", "-p:OptimizationPreference=Size", "-p:InvariantGlobalization=true",
                                 "-p:UseSystemResourceKeys=true", "-p:EventSourceSupport=false", "-p:DebuggerSupport=false",
                                 "-p:MetricsSupport=false", "-p:HttpActivityPropagationSupport=false",
                                 "-p:NullabilityInfoContextSupport=false", "-p:XmlResolverIsNetworkingEnabledByDefault=false",
                                 "-p:StackTraceSupport=false", "-p:InvariantTimezone=true"); WasmOpt = @("-Oz") }
}

$RepoRoot = [IO.Path]::GetFullPath("../../../..", $PSScriptRoot)
if (!$PackagesPath)
{
    $PackagesPath = Join-Path $RepoRoot "artifacts" "packages" $Config "Shipping"
}
$PackagesPath = (Resolve-Path $PackagesPath).Path
if (!$WorkRoot)
{
    $WorkRoot = Join-Path $RepoRoot "artifacts" "naot-llvm-browser-size"
}

$IlcPackage = Get-ChildItem $PackagesPath -Filter "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg" |
    Where-Object { $_.Name -match "^Microsoft\.DotNet\.ILCompiler\.LLVM\.\d" -and $_.Name -notlike "*.symbols.nupkg" } | Select-Object -First 1
if (!$IlcPackage)
{
    Write-Error "Microsoft.DotNet.ILCompiler.LLVM package not found in '$PackagesPath'"
}
$PackageVersion = $IlcPackage.BaseName.Substring("Microsoft.DotNet.ILCompiler.LLVM.".Length)
$Dotnet = Join-Path $RepoRoot ($IsWindows ? "dotnet.cmd" : "dotnet.sh")
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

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
$Node = Get-NodeExecutable

$Results = @()
foreach ($App in $Apps)
{
    $SourceDir = $App -eq "blazor" ? (Join-Path $PSScriptRoot ".." "smoke-test-blazor") : (Join-Path $PSScriptRoot "worker-app")
    $ProjectName = $App -eq "blazor" ? "BlazorSmokeTest" : "WorkerApp"

    foreach ($Variant in $Variants)
    {
        $Lever = $Levers[$Variant]
        if (!$Lever)
        {
            Write-Error "Unknown variant '$Variant' (known: $($Levers.Keys -join ', '))"
        }

        $WorkDir = Join-Path $WorkRoot "$App-$Variant"
        $AppDir = Join-Path $WorkDir "app"
        $PublishDir = Join-Path $WorkDir "publish"

        if (!$NoPublish)
        {
            if (Test-Path $WorkDir)
            {
                Remove-Item -Recurse -Force $WorkDir
            }
            New-Item -ItemType Directory -Force $AppDir | Out-Null
            "<Project />" > (Join-Path $WorkDir "Directory.Build.props")
            "<Project />" > (Join-Path $WorkDir "Directory.Packages.props")
            # Extra ILC arguments that have no MSBuild property of their own.
            @"
<Project>
  <ItemGroup>
    <IlcArg Include="`$(SizeIlcArgs)" Condition="'`$(SizeIlcArgs)' != ''" />
  </ItemGroup>
</Project>
"@ > (Join-Path $WorkDir "Directory.Build.targets")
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
            Copy-Item -Recurse (Join-Path $SourceDir "*") $AppDir
            if ($Lever.Upstream)
            {
                $Project = Join-Path $AppDir "$ProjectName.csproj"
                # A browser application of the .NET SDK runtime needs the WebAssembly SDK.
                (Get-Content $Project) | Where-Object { $_ -notmatch "ILCompiler\.LLVM|<DotNetJsApi>" } |
                    ForEach-Object { $_.Replace('Sdk="Microsoft.NET.Sdk"', 'Sdk="Microsoft.NET.Sdk.WebAssembly"') } | Set-Content $Project
            }

            Push-Location $AppDir
            try
            {
                # The mstat file also makes the linker write a map of the module, which the analysis reads.
                & $Dotnet publish "$ProjectName.csproj" -r browser-wasm -c Release -o $PublishDir "-p:IlcLlvmPackageVersion=$PackageVersion" `
                    "-p:IlcGenerateMstatFile=true" @($Lever.Args) | Out-File (Join-Path $WorkDir "publish.log")
                if ($LastExitCode -ne 0)
                {
                    Get-Content (Join-Path $WorkDir "publish.log") | Select-Object -Last 30 | Write-Host
                    Write-Warning "Publishing '$App' ($Variant) failed"
                    continue
                }
            }
            finally
            {
                Pop-Location
            }
        }

        # The WebAssembly SDK puts a fingerprint in the name ("dotnet.native.<hash>.wasm").
        $Wasm = Get-ChildItem $PublishDir -Recurse -Filter "dotnet.native*.wasm" | Where-Object { ($_.Name -match '^dotnet\.native(\.[a-z0-9]+)?\.wasm$') -and ($_.Name -ne "dotnet.native.debug.wasm") } |
            Select-Object -First 1 -ExpandProperty FullName
        $LinkMap = Get-ChildItem $AppDir -Recurse -Filter "$ProjectName.linkmap" | Select-Object -First 1 -ExpandProperty FullName

        if ($Lever.WasmOpt)
        {
            # These variants disable the publish pass to measure one unrestricted pass on a copy.
            $Optimized = Join-Path $WorkDir "dotnet.native.wasm-opt.wasm"
            & wasm-opt @($Lever.WasmOpt) --strip-dwarf --strip-producers $Wasm -o $Optimized
            if ($LastExitCode -ne 0)
            {
                Write-Error "wasm-opt failed"
            }
            $Wasm = $Optimized
        }

        $JsonPath = Join-Path $WorkDir "size.json"
        $MapArgs = $LinkMap ? @("--linkmap", $LinkMap) : @()
        & $Node (Join-Path $PSScriptRoot "analyze-wasm-size.mjs") --wasm $Wasm @MapArgs --publish $PublishDir `
            --app $App --variant $Variant --out $JsonPath | Out-File (Join-Path $WorkDir "size.txt")
        if ($LastExitCode -ne 0)
        {
            Write-Warning "Analyzing '$App' ($Variant) failed"
            continue
        }
        $Results += Get-Content $JsonPath | ConvertFrom-Json
    }
}

# One row per application and lever: what a browser downloads, and the module alone.
$Results | ForEach-Object {
    [pscustomobject]@{
        app = $_.app; variant = $_.variant
        wasm = $_.wasm.raw; wasm_br = $_.wasm.brotli
        download = $_.download.raw; download_br = $_.download.brotli
    }
} | Format-Table -AutoSize | Out-String | Write-Host
$Results | ConvertTo-Json -Depth 10 | Out-File (Join-Path $WorkRoot "summary.json")
