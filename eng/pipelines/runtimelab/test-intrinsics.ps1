# Compile the actual ISA declarations and helpers for inspection by the host compiler tests.
# The numerical comparisons run on a Windows x64 host with the native runtime baseline.
[CmdletBinding()]
param(
    [string]$Config = 'Release',
    [string]$DotNet = './dotnet.cmd'
)

$ErrorActionPreference = 'Stop'
Push-Location ([IO.Path]::GetFullPath('../../..', $PSScriptRoot))
try {
    $dir = "$PWD/artifacts/tests/llvm-intrinsics/$Config"
    $runtime = 'src/coreclr/nativeaot/Runtime'
    $clang = "$env:ProgramFiles/LLVM/bin/clang++.exe"
    if (!(Test-Path $clang)) { $clang = 'clang++.exe' }
    foreach ($arch in 'x86', 'arm64', 'x64') {
        $target = "$dir/$arch"
        New-Item -ItemType Directory -Force -Path $target | Out-Null
        $defines = @('-DTARGET_LLVM')
        if ($arch -ne 'x86') { $defines += @('-DHOST_64BIT', '-DTARGET_64BIT') }
        & $clang -E -P -C -x c++ @defines "-I$runtime/Llvm" "${runtime}.Base/src/AsmOffsets.cspp" -o "$target/AsmOffsets.cs"
        if ($LASTEXITCODE) { throw "Generating $arch offsets failed" }

        & $DotNet build src/coreclr/nativeaot/System.Private.CoreLib/src/System.Private.CoreLib.csproj -c $Config `
            -p:NativeAotLlvm=true -p:TargetOS=windows "-p:TargetArchitecture=$arch" `
            "-p:ILLinkSubstitutionsXmlIntermediatePath=$target/ILLink.Substitutions.xml" `
            "-p:NativeAotLlvmAsmOffsets=$target/AsmOffsets.cs" "-p:RuntimeBinDir=$target/"
        if ($LASTEXITCODE) { throw "Building $arch CoreLib failed" }
        Copy-Item "$target/aotsdk/llvm/System.Private.CoreLib.dll" "$dir/$arch.dll"
    }

    & $DotNet test src/coreclr/tools/aot/ILCompiler.Compiler.Tests/ILCompiler.Compiler.Tests.csproj -c $Config `
        -p:NativeAotLlvm=true "-p:NativeAotLlvmAsmOffsets=$dir/x64/AsmOffsets.cs" "-p:LlvmIntrinsicTestDir=$dir" `
        --filter "FullyQualifiedName~ILCompiler.Compiler.Tests.LlvmIntrinsicTests"
    if ($LASTEXITCODE) { throw 'LLVM intrinsic tests failed' }
}
finally {
    Pop-Location
}
