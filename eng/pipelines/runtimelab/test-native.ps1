# Build the native dependencies and run the smoke tests of a native target (win-x64, win-x86, linux-x64, ...)
# with the published LLVM compiler. The target architecture defaults to the host's.
# The compiler of the host targets x86 too, so for win-x86 build it first, then the target runtime and libraries with "-a x86".
# "-Arch arm" or "-Arch armv6" cross-builds for linux-arm or linux-armv6 against the sysroot "-Sysroot" and runs the tests
# in QEMU as a Cortex-A7 or an ARM1176.
[CmdletBinding()]
param(
    [string]$Config = "Release",
    [string]$Arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [string]$Sysroot = $env:ROOTFS_DIR
)
$ErrorActionPreference = 'Stop'
$RepoRoot = [IO.Path]::GetFullPath('../../..', $PSScriptRoot)
$env:MSBUILDDISABLENODEREUSE = '1'

$HostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$OS = $IsWindows ? 'windows' : ($IsMacOS ? 'osx' : 'linux')
$ExeExt = $IsWindows ? '.exe' : ''
$Script = $IsWindows ? 'cmd' : 'sh'
# cmd.exe splits arguments at "=", so build.cmd takes the value of a CMake define as the next argument; build.sh takes one argument.
$SmokeTestsDefine = $IsWindows ? @('-DCLR_CMAKE_NATIVEAOT_LLVM_SMOKE_TESTS', 'ON') : @('-DCLR_CMAKE_NATIVEAOT_LLVM_SMOKE_TESTS=ON')

# linux-armv6 is the "arm" architecture with another runtime identifier (see the builds of the runtime).
$IsArmV6 = $Arch -eq 'armv6'
$IsArm32 = $IsArmV6 -or ($Arch -eq 'arm' -and [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'Arm')
$CrossNativeOptions = @()
$CrossOptions = @()
$Runner = @()
if ($IsArm32)
{
    $Arch = 'arm'
    $env:ROOTFS_DIR = $Sysroot
    $CrossNativeOptions = @('cross')
    $CrossOptions = @("-p:SysRoot=$Sysroot", '-p:LinkerFlavor=lld')
    $Runner = @('qemu-arm-static')
    # In variables, so that the processes that a test starts get the CPU and the sysroot too (through binfmt_misc).
    $env:QEMU_CPU = 'cortex-a7'
    $env:QEMU_LD_PREFIX = $Sysroot
    # For the tests that depend on what QEMU does not emulate.
    $env:NAOT_LLVM_TEST_QEMU = '1'
}
if ($IsArmV6)
{
    $SmokeTestsDefine += 'cmakeargs', '-DCLR_ARM_ARCH=armv6'
    # The libraries have the runtime identifier linux-armv6, which the SDK of .NET has no NativeAOT compiler for. So the
    # tests keep linux-arm, and "src/tests/Directory.Build.targets" gives them the target of ARMv6.
    $CrossOptions += '-p:TargetRid=linux-armv6', '-p:RuntimeIdentifier=linux-arm'
    $env:QEMU_CPU = 'arm1176'
    $env:NAOT_LLVM_TEST_QEMU_ARMV6 = '1'
}

# Runs a test application, in QEMU when it is for another processor.
function Invoke-TestApplication([string]$Path)
{
    if ($Runner) { & $Runner[0] $Path } else { & $Path }
}

Push-Location $RepoRoot
try
{
    $ToolDir = "$RepoRoot/artifacts/bin/coreclr/$OS.$HostArch.$Config/ilc-published/"
    $TestDir = "$RepoRoot/artifacts/tests/coreclr/$OS.$Arch.$Config/nativeaot/SmokeTests"
    & "./src/tests/build.$Script" nativeaot $Config $Arch @CrossNativeOptions skipmanaged skipgeneratelayout tree nativeaot cmakeargs @SmokeTestsDefine /p:NativeCodeGen=llvm
    if ($LASTEXITCODE) { throw 'Building native test dependencies failed' }

    function Test-NativeProject([string]$Project, [string[]]$BuildOptions = @(), [int]$Copies = 1)
    {
        $Name = Split-Path $Project -Leaf
        $Directory = $Project.Contains('/') ? (Split-Path $Project -Parent) : $Project
        $Path = "$Directory/$Name"
        Write-Host "Testing $Project $BuildOptions"
        & "./dotnet.$Script" build "src/tests/nativeaot/SmokeTests/$Path.csproj" -c $Config -t:BuildNativeAot `
            -p:NativeCodeGen=llvm -p:TestBuildMode=nativeaot "-p:TargetArchitecture=$Arch" "-p:TargetOS=$OS" "-p:LibrariesConfiguration=$Config" `
            "-p:IlcToolsPath=$ToolDir" -p:IlcUseEnvironmentalTools=false -p:IlcMaxLlvmModuleCount=8 @CrossOptions @BuildOptions
        if ($LASTEXITCODE) { throw "Building $Project failed" }

        if ($Name -eq 'SharedLibrary')
        {
            Copy-Item "$TestDir/$Path/SharedLibraryDriver$ExeExt" "$TestDir/$Path/native/SharedLibrary$ExeExt" -Force
        }
        # The P/Invoke library is next to the managed test, one level above its executable.
        Push-Location "$TestDir/$Path"
        try
        {
            if ($Copies -eq 1)
            {
                Invoke-TestApplication "./native/$Name$ExeExt"
                if ($LASTEXITCODE -ne 100) { throw "$Project exited with $LASTEXITCODE (expected 100)" }
            }
            else
            {
                # Run the copies at the same time. Each writes to its own log, which is shown if it fails.
                $Runs = foreach ($Copy in 1..$Copies)
                {
                    $Log = "$TestDir/$Path/native/$Name.$Copy.log"
                    $Command = $Runner + "./native/$Name$ExeExt"
                    $Arguments = $Command.Count -gt 1 ? @{ ArgumentList = $Command[1..($Command.Count - 1)] } : @{}
                    $Process = Start-Process $Command[0] @Arguments -WorkingDirectory "$TestDir/$Path" -NoNewWindow -PassThru `
                        -RedirectStandardOutput $Log -RedirectStandardError "$Log.err"
                    $null = $Process.Handle # Keeps the exit code available after the process ends.
                    @{ Process = $Process; Log = $Log }
                }
                foreach ($Run in $Runs)
                {
                    $Run.Process.WaitForExit()
                    if ($Run.Process.ExitCode -ne 100)
                    {
                        Get-Content $Run.Log, "$($Run.Log).err" | Write-Host
                        throw "$Project exited with $($Run.Process.ExitCode) (expected 100)"
                    }
                }
            }
        }
        finally
        {
            Pop-Location
        }
    }

    foreach ($Project in 'PInvoke', 'SharedLibrary', 'WasmThreads', 'WasmThreads/GcPollLoops',
             'Exceptions', 'UnitTests', 'Reflection', 'DynamicGenerics', 'FrameworkStrings/Baseline',
             'StackTraceMetadata', 'Preinitialization', 'StaticFieldValues', 'LlvmDiagnostics', 'LlvmCodegen', 'LlvmCodegen/ShadowStackStaleRoots',
             'LlvmCodegen/SufficientExecutionStack', 'LlvmCodegen/DefaultSort', 'LlvmCodegen/NativeExceptionUnwind',
             'LlvmCodegen/GuardedDevirtualization', 'LlvmCodegen/ThreadData', 'LlvmCodegen/RuntimeAsync', 'LlvmCodegen/LoopSpills')
    {
        Test-NativeProject $Project
    }

    # The GC of 64-bit targets uses regions instead of segments.
    if ($IsWindows -and $Arch -eq 'x86')
    {
        Test-NativeProject 'LlvmCodegen/GcBricks'
    }

    # TODO-LLVM: Link the C host of the static library test with the Unix linker too.
    if ($IsWindows)
    {
        Test-NativeProject 'StaticLibrary'
    }

    # Check the ordered COFF sections before the linker merges them into the final image.
    if ($IsWindows)
    {
        $ReadObj = "$env:ProgramFiles/LLVM/bin/llvm-readobj.exe"
        if (!(Test-Path $ReadObj)) { $ReadObj = 'llvm-readobj.exe' }
        $ObjDir = "$RepoRoot/artifacts/tests/coreclr/obj/$OS.$Arch.$Config/Managed/nativeaot/SmokeTests"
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
    }

    # Check the ordered Mach-O sections of the LLVM data object, before the linker merges them.
    if ($IsMacOS)
    {
        $ObjDir = "$RepoRoot/artifacts/tests/coreclr/obj/$OS.$Arch.$Config/Managed/nativeaot/SmokeTests"
        $Sections = & llvm-objdump --section-headers "$ObjDir/UnitTests/UnitTests/native/UnitTests.data.o" | Out-String
        if ($LASTEXITCODE -or $Sections -notmatch '__modules') { throw 'Expected a __DATA,__modules section in the LLVM data object' }
    }

    # Volatile accesses of a weakly ordered target must be acquire loads and release stores (ldar/stlr or the LDAPR form).
    if ($Arch -eq 'arm64' -and !$IsWindows)
    {
        $Disassembly = & llvm-objdump -d --no-show-raw-insn "$TestDir/WasmThreads/WasmThreads/native/WasmThreads$ExeExt" | Out-String
        if ($LASTEXITCODE -or $Disassembly -notmatch '\bldapr?\w*\b|\bldar\w*\b' -or $Disassembly -notmatch '\bstlr\w*\b')
        {
            throw 'Expected ldar/stlr in the code of the ordered volatile accesses'
        }
    }

    # With AVX2, Vector<T> has 32 bytes and the vectors of 256 bits are hardware accelerated.
    if ($Arch -in 'x64', 'x86')
    {
        Test-NativeProject 'LlvmCodegen' @('-p:IlcInstructionSet=avx2')
    }

    # The suspension and resumption of runtime async methods in code that is not optimized.
    Test-NativeProject 'LlvmCodegen/RuntimeAsync' @('-p:Optimize=false')

    # Exercise the fallback unwinder too, including a library with suppressed stack traces.
    foreach ($Project in 'SharedLibrary', 'WasmThreads/GcPollLoops', 'Exceptions', 'LlvmDiagnostics', 'LlvmCodegen/ShadowStackStaleRoots')
    {
        Test-NativeProject $Project @('-p:IlcLlvmExceptionHandlingModel=emulated', '-p:NativeDebugSymbols=false')
    }

    # The JIT's GC stress collects at each safe point the first time a thread reaches it; heap verification then
    # checks the heap. A root that the shadow stack walk misses frees a live object in some runs only, depending
    # on which thread reaches a safe point first, so run several copies at once, twice.
    $env:DOTNET_HeapVerify = '1'
    try
    {
        foreach ($Round in 1..2)
        {
            Test-NativeProject 'WasmThreads' @('-p:IlcJitGcStress=true') -Copies 8
        }

        # A method that leaves because its callee threw returns an undefined value, which must not become a root.
        Test-NativeProject 'Exceptions' @('-p:IlcJitGcStress=true', '-p:IlcLlvmExceptionHandlingModel=emulated', '-p:NativeDebugSymbols=false')
    }
    finally
    {
        Remove-Item Env:DOTNET_HeapVerify
    }

    # The release builds above have no native debug info. Build one app with it and check that the PDB lists managed sources.
    if ($IsWindows)
    {
        Test-NativeProject 'UnitTests' @('-p:NativeDebugSymbols=true')
        $Pdb = "$TestDir/UnitTests/UnitTests/native/UnitTests.pdb"
        $PdbUtil = "$env:ProgramFiles/LLVM/bin/llvm-pdbutil.exe"
        if (!(Test-Path $PdbUtil)) { $PdbUtil = 'llvm-pdbutil.exe' }
        $Files = & $PdbUtil dump -files $Pdb | Out-String
        if ($LASTEXITCODE) { throw 'Reading the PDB failed' }
        if ($Files -notmatch 'UnitTests.BasicThreading\.cs' -or $Files -notmatch 'System\.Private\.CoreLib.+System.Object\.cs')
        {
            throw 'Expected the PDB of the debug build to list the managed sources'
        }
    }
}
finally
{
    Pop-Location
}

# The tests return 100 on success. Do not propagate that exit code to the CI runner.
exit 0
