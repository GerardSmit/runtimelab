# Build the native dependencies and run the win-x64 smoke tests with the published LLVM compiler.
[CmdletBinding()]
param([string]$Config = "Release")
$ErrorActionPreference = 'Stop'
$RepoRoot = [IO.Path]::GetFullPath('../../..', $PSScriptRoot)
$env:MSBUILDDISABLENODEREUSE = '1'

Push-Location $RepoRoot
try
{
    $ToolDir = "$RepoRoot/artifacts/bin/coreclr/windows.x64.$Config/ilc-published/"
    $TestDir = "$RepoRoot/artifacts/tests/coreclr/windows.x64.$Config/nativeaot/SmokeTests"
    ./src/tests/build.cmd nativeaot $Config x64 skipmanaged skipgeneratelayout tree nativeaot cmakeargs -DCLR_CMAKE_NATIVEAOT_LLVM_SMOKE_TESTS ON /p:NativeCodeGen=llvm
    if ($LASTEXITCODE) { throw 'Building native test dependencies failed' }

    function Test-NativeProject([string]$Project, [string[]]$BuildOptions = @())
    {
        $Name = Split-Path $Project -Leaf
        $Directory = $Project.Contains('/') ? (Split-Path $Project -Parent) : $Project
        $Path = "$Directory/$Name"
        Write-Host "Testing $Project $BuildOptions"
        ./dotnet.cmd build "src/tests/nativeaot/SmokeTests/$Path.csproj" -c $Config -t:BuildNativeAot `
            -p:NativeCodeGen=llvm -p:TestBuildMode=nativeaot -p:TargetArchitecture=x64 -p:TargetOS=windows "-p:LibrariesConfiguration=$Config" `
            "-p:IlcToolsPath=$ToolDir" -p:IlcUseEnvironmentalTools=false -p:IlcMaxLlvmModuleCount=8 @BuildOptions
        if ($LASTEXITCODE) { throw "Building $Project failed" }

        if ($Name -eq 'SharedLibrary')
        {
            Copy-Item "$TestDir/$Path/SharedLibraryDriver.exe" "$TestDir/$Path/native/SharedLibrary.exe" -Force
        }
        # The P/Invoke library is next to the managed test, one level above its executable.
        Push-Location "$TestDir/$Path"
        try
        {
            $Expected = $Name -in 'WasmThreads', 'GcPollLoops', 'SharedLibrary', 'LlvmDiagnostics' ? 100 : 0
            & "./native/$Name.exe"
            if ($LASTEXITCODE -ne $Expected) { throw "$Project exited with $LASTEXITCODE (expected $Expected)" }
        }
        finally
        {
            Pop-Location
        }
    }

    foreach ($Project in 'PInvoke', 'SharedLibrary', 'WasmThreads', 'WasmThreads/GcPollLoops',
             'Exceptions', 'UnitTests', 'Reflection', 'DynamicGenerics', 'FrameworkStrings/Baseline',
             'StackTraceMetadata', 'Preinitialization', 'LlvmDiagnostics')
    {
        Test-NativeProject $Project
    }

    # Check the ordered COFF sections before the linker merges them into the final image.
    $ReadObj = "$env:ProgramFiles/LLVM/bin/llvm-readobj.exe"
    if (!(Test-Path $ReadObj)) { $ReadObj = 'llvm-readobj.exe' }
    $ObjDir = "$RepoRoot/artifacts/tests/coreclr/obj/windows.x64.$Config/Managed/nativeaot/SmokeTests"
    $Sections = (& $ReadObj --sections "$ObjDir/UnitTests/UnitTests/native/UnitTests.data.obj" | Out-String) -split 'Section \{'
    if ($LASTEXITCODE) { throw 'Reading COFF sections failed' }
    foreach ($Name in '.modules$I', '.rsrc$01', '.rsrc$02')
    {
        $Section = $Sections | Where-Object { $_.Contains("Name: $Name ") }
        if (!$Section -or $Section -notmatch 'IMAGE_SCN_MEM_READ' -or $Section -match 'IMAGE_SCN_MEM_(WRITE|EXECUTE)')
        {
            throw "Expected a read-only $Name section in the LLVM data object"
        }
    }

    # Exercise the fallback unwinder too, including a library with suppressed stack traces.
    foreach ($Project in 'SharedLibrary', 'WasmThreads/GcPollLoops', 'Exceptions', 'LlvmDiagnostics')
    {
        Test-NativeProject $Project @('-p:IlcLlvmExceptionHandlingModel=emulated', '-p:NativeDebugSymbols=false')
    }
}
finally
{
    Pop-Location
}

# The last test returns 100 on success. Do not propagate that exit code to the CI runner.
exit 0
