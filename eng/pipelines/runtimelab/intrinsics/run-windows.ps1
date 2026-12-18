# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Run from a VS x64 developer shell with the .NET 11 SDK and clang 22.
# Supply the LLVM ILC launcher, matching win-x64 CoreLib and native aotsdk.
param(
    [Parameter(Mandatory)][string] $Ilc,
    [Parameter(Mandatory)][string] $CoreLib,
    [Parameter(Mandatory)][string] $AotSdk,
    [switch] $Benchmark,
    [switch] $BenchmarkAll,
    [switch] $BenchmarkWorkloads,
    [switch] $BenchmarkWorkloadsAll,
    [string[]] $Workloads = @(),
    [int[]] $Seeds = @(13, 72345, 20261218, 123456789),
    [ValidateRange(1, 1000000)][int] $Iterations = 2048
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../../../.."
$Ilc = (Resolve-Path $Ilc).Path
$CoreLib = (Resolve-Path $CoreLib).Path
$AotSdk = (Resolve-Path $AotSdk).Path
$out = New-Item -ItemType Directory -Force "$root/artifacts/tests/llvm-intrinsics/win-x64"
$isa = 'x86-64-v3,aes,aes_v256'
function Invoke-Checked([string] $Tool) {
    & $Tool @args
    if ($LASTEXITCODE) { throw "$Tool exited with $LASTEXITCODE" }
}

Push-Location $out
try {
    Copy-Item "$PSScriptRoot/Differential*.cs" .
    Copy-Item "$root/src/coreclr/nativeaot/BuildIntegration/WindowsAPIs.txt" .
    Copy-Item $CoreLib System.Private.CoreLib.dll
    $build = @('-c', 'Release', '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false',
               '-p:ImportDirectoryPackagesProps=false')
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <OutputType>Exe</OutputType>
    <StartupObject>WindowsFuzz</StartupObject>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Differential*.cs" />
  </ItemGroup>
</Project>
'@ | Set-Content Host.csproj
    Invoke-Checked dotnet build Host.csproj @build
    $hostDll = 'bin/Release/net11.0/Host.dll'
    Invoke-Checked dotnet $hostDll

    # Compile the same generated source against each compiler's CoreLib.
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <PublishAot>true</PublishAot>
    <NativeLib>Shared</NativeLib>
    <InvariantGlobalization>true</InvariantGlobalization>
    <NoWarn>$(NoWarn);SYSLIB5004;CA1857</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Fuzz.cs;Differential.Workloads.cs" />
    <LinkerArg Include="/map:stock.map" />
  </ItemGroup>
</Project>
'@ | Set-Content Fuzz.csproj
    Invoke-Checked dotnet publish Fuzz.csproj @build -r win-x64 "-p:IlcInstructionSet=$($isa.Replace(',', '%2C'))" -o published
    Copy-Item published/Fuzz.dll stock.dll

    $sdk = dotnet --list-sdks | Where-Object { $_ -match '^11\.' } | Select-Object -Last 1
    if ($sdk -notmatch '^(\S+) \[(.*)\]$') { throw 'Missing .NET 11 SDK' }
    $csc = "$($Matches[2])/$($Matches[1])/Roslyn/bincore/csc.dll"
    Invoke-Checked dotnet $csc /unsafe /optimize /nostdlib /target:library /nologo /nowarn:SYSLIB5004 /r:System.Private.CoreLib.dll Fuzz.cs Differential.Workloads.cs
    Invoke-Checked $Ilc Fuzz.dll --nativelib --initassembly:System.Private.CoreLib `
        '--generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN' --runtimeknob:RUNTIME_IDENTIFIER=win-x64 `
        --feature:System.StartupHookProvider.IsSupported=false --export-unmanaged-entrypoints --targetos:windows `
        --targetarch:x64 -O --resourcekeys:System.Private.CoreLib --reflectiondata:none "--instruction-set:$isa" `
        --directpinvokelist:WindowsAPIs.txt --feature:System.Diagnostics.Tracing.EventSource.IsSupported=false `
        --feature:System.Globalization.Invariant=true --feature:System.Reflection.IsReflectionExecutionAvailable=false `
        -r System.Private.CoreLib.dll --exportsfile:llvm.def --codegen:llvm --codegenopt:MaxLlvmModuleCount=8 -o llvm.o

    $objects = @()
    foreach ($bc in Get-Content llvm.results.txt) {
        $obj = [IO.Path]::ChangeExtension($bc, 'obj')
        Invoke-Checked clang --target=x86_64-pc-windows-msvc -O2 -Wno-override-module '-msse4.2' -mcrc32 -mpopcnt -c $bc -o $obj
        $objects += $obj
    }
    Invoke-Checked link.exe /nologo /machine:x64 /dll /incremental:no '/opt:ref,icf' /map:llvm.map /def:llvm.def `
        /out:llvm.dll "/libpath:$AotSdk" "$AotSdk/dllmain.obj" "$AotSdk/bootstrapperdll.Llvm.obj" @objects `
        Runtime.Llvm.lib standalonegc-disabled.Llvm.lib EmulatedExceptionHandling.lib NativeExceptionHandling.lib `
        aotminipal.lib eventpipe-disabled.lib System.Globalization.Native.Aot.lib System.IO.Compression.Native.Aot.lib `
        zlibstatic.lib brotlicommon.lib brotlienc.lib brotlidec.lib zstd_static.lib advapi32.lib bcrypt.lib crypt32.lib `
        iphlpapi.lib kernel32.lib mswsock.lib ncrypt.lib normaliz.lib ntdll.lib ole32.lib oleaut32.lib secur32.lib `
        Synchronization.lib user32.lib version.lib ws2_32.lib

    if ($BenchmarkAll) {
        Invoke-Checked dotnet $hostDll --benchmark-all
    } elseif ($Benchmark) {
        Invoke-Checked dotnet $hostDll --benchmark
    }

    if ($BenchmarkWorkloadsAll -or $Workloads.Count) {
        Invoke-Checked dotnet $hostDll --benchmark-workloads-all @Workloads
    } elseif ($BenchmarkWorkloads) {
        Invoke-Checked dotnet $hostDll --benchmark-workloads
    }
    Invoke-Checked dotnet $hostDll --stress-transitions
    foreach ($seed in $Seeds) {
        Write-Host "Seed $seed"
        Invoke-Checked dotnet $hostDll $seed $Iterations
    }
}
finally {
    Pop-Location
}
