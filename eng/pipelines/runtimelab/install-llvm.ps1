[CmdletBinding(PositionalBinding=$false)]
param(
    [string]$CloneDir = $null,
    [ValidateSet("Debug","Release","Checked")][string[]]$Configs = @("Debug","Release"),
    [string]$Path = "llvm-project",
    [string]$Arch = $null,
    [switch]$CI,
    [switch]$NoClone,
    [switch]$NoBuild
)
$ErrorActionPreference="Stop"
. $PSScriptRoot/ci-variables.ps1

if (!(gcm git -ErrorAction SilentlyContinue))
{
   Write-Error "Unable to find 'git' in PATH"
}
if (!(gcm cmake -ErrorAction SilentlyContinue))
{
   Write-Error "Unable to find 'cmake' in PATH"
}

if ($CloneDir)
{
    New-Item -ItemType Directory -Path $CloneDir -Force
    Set-Location -Path $CloneDir
}

if (!$Arch)
{
    $Arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
}

$LlvmConfig = (Get-ToolsConfig).llvm
$LlvmProjectTag = $LlvmConfig.tag
if ($NoClone)
{
    if (!(Test-Path $Path))
    {
        Write-Error "$Path repository not present in the current directory"
    }

    pushd $Path
    git checkout $LlvmProjectTag
    popd
    if ($LastExitCode -ne 0)
    {
        Write-Error "git checkout failed (fetch the missing tag with 'git fetch --all --tags')"
    }
}
else
{
    $DepthOption = if ($CI) {"--depth","1"} else {}
    git clone https://github.com/llvm/llvm-project $Path --branch $LlvmProjectTag $DepthOption
    if ($LastExitCode -ne 0)
    {
        Write-Error "git clone failed"
    }
}

$LlvmHead = git -C $Path rev-parse HEAD
if ($LlvmHead -ne $LlvmConfig.commit)
{
    Write-Error "$Path is at $LlvmHead, expected $($LlvmConfig.commit) ($LlvmProjectTag). Update tools.json if the LLVM version changed."
}

# Pick the CMake generator matching the newest installed Visual Studio (2026 or 2022).
$CmakeGenerator = "Unix Makefiles"
$CmakeToolset = "host=x64"
if ($IsWindows)
{
    $CmakeGenerator = "Visual Studio 18 2026"
    $VsWhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio/Installer/vswhere.exe"
    if (Test-Path $VsWhere)
    {
        $VsMajorVersion = (& $VsWhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion | Select-Object -First 1) -replace '\..*$', ''
        if ($VsMajorVersion -eq "17")
        {
            $CmakeGenerator = "Visual Studio 17 2022"
        }

        # TODO-LLVM: builds LLVM with the v143 toolset if the default one is newer than MSVC 14.50. MSVC 14.52 drops the
        # initialization of two locals in PPCDAGToDAGISel::foldBoolExts, which makes ILC crash for the GameCube and the
        # Wii; remove once the default toolset of the build machines compiles it correctly. See issue #910.
        $VsPath = & $VsWhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
        $MsvcVersionFile = "$VsPath/VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt"
        if ($VsPath -and (Test-Path $MsvcVersionFile) -and [version](Get-Content $MsvcVersionFile -TotalCount 1).Trim() -ge [version]"14.51")
        {
            $CmakeToolset = "v143,host=x64"
        }
    }
}

# There is no [C/c]hecked LLVM config, so change to Debug
foreach ($Config in $Configs | % { if ($_ -eq "Checked") { "Debug" } else { $_ } } | Select-Object -Unique)
{
    pushd $Path
    $BuildDirName = "build-$($Config.ToLower())"
    New-Item -ItemType Directory $BuildDirName -Force

    $BuildDirPath = "$pwd/$BuildDirName"
    $SourceDirName = "$pwd/llvm"
    popd

    $LlvmConfig = $Config -eq "Release" ? "Release" : "Debug"
    $CmakeConfigureCommandLine =
        "-G", $CmakeGenerator,
        "-S", $SourceDirName,
        "-B", $BuildDirPath,
        "-DLLVM_INCLUDE_BENCHMARKS=OFF",
        "-DLLVM_ENABLE_TERMINFO=0",
        # NAOT-LLVM: The LLVM32 JIT can emit console objects in process.
        "-DLLVM_TARGETS_TO_BUILD=WebAssembly;PowerPC;Mips;ARM",
        "-DCMAKE_BUILD_TYPE=$LlvmConfig"
    if ($IsWindows)
    {
        $RuntimeLibrary = $LlvmConfig -eq "Release" ? "MultiThreaded" : "MultiThreadedDebug"
        # The JIT reads no PDB files. The DIA SDK needs ATL, which not every toolset has.
        $CmakeConfigureCommandLine += "-DCMAKE_MSVC_RUNTIME_LIBRARY=$RuntimeLibrary", "-T$CmakeToolset", "-DLLVM_ENABLE_DIA_SDK=OFF"
    }
    elseif ($IsMacOS)
    {
        # The JIT links LLVM statically and ships in the host packages: target the same macOS version as
        # the runtime (configurecompiler.cmake), and do not pick up libraries installed by Homebrew.
        $CmakeConfigureCommandLine +=
            "-DCMAKE_OSX_ARCHITECTURES=$($Arch -eq "x64" ? "x86_64" : $Arch)",
            "-DCMAKE_OSX_DEPLOYMENT_TARGET=14.0",
            "-DLLVM_ENABLE_ZSTD=OFF",
            "-DLLVM_ENABLE_LIBXML2=OFF"
    }
    elseif ($env:ROOTFS_DIR)
    {
        # This logic was copied from gen-buildsys.sh. Maybe we should just call it here directly?
        $RepoRoot = Split-Path $PSScriptRoot | Split-Path | Split-Path
        # We're assuming here that the sysroot is coming from our CI docker images.
        $TargetTriple = (Get-ChildItem $env:ROOTFS_DIR/usr/lib/gcc).Name

        bash -c "build_arch=$Arch compiler=clang source $RepoRoot/eng/common/native/init-compiler.sh && set | grep -e CC -e CXX -e LDFLAGS" |
            ForEach-Object {
                # Split the "<name>=<value>" line into the variable's name and value.
                $name, $value = $_ -Split '=', 2
                # Define it as a process-level environment variable in PowerShell.
                Set-Content ENV:$name $value
            }
        $env:TARGET_BUILD_ARCH = $Arch # Used by toolchain.cmake
        $CmakeConfigureCommandLine +=
            "-DCMAKE_TOOLCHAIN_FILE=$RepoRoot/eng/common/cross/toolchain.cmake",
            "-DLLVM_HOST_TRIPLE=$TargetTriple",
            "-DCMAKE_ASM_COMPILER_VERSION=18.1.2" # Workaround for https://gitlab.kitware.com/cmake/cmake/-/issues/22995.
    }

    Write-Host "Invoking CMake configure: 'cmake $CmakeConfigureCommandLine'"
    cmake @CmakeConfigureCommandLine || Write-Error "CMake configure failed"

    if (!$NoBuild)
    {
        $CmakeBuildCommandLine =
            "--build", $BuildDirPath,
            "--parallel", $([Environment]::ProcessorCount),
            "--config", $LlvmConfig,
            "--target", "LLVMCore", "LLVMBitWriter", "LLVMAsmParser", "LLVMPasses", "LLVMInstCombine", "LLVMPowerPCCodeGen", "LLVMPowerPCAsmParser", "LLVMMipsCodeGen", "LLVMARMCodeGen"

        Write-Host "Invoking Cmake build: 'cmake $CmakeBuildCommandLine'"
        cmake @CmakeBuildCommandLine || Write-Error "CMake build failed"
    }

    $LlvmCmakeConfigPath = "$BuildDirPath/lib/cmake/llvm"
    if ($CI)
    {
        $LlvmCmakeConfigEnvVarName = "LLVM_CMAKE_CONFIG"
    }
    else
    {
        $LlvmCmakeConfigEnvVarName = $Config -eq "Release" ? "LLVM_CMAKE_CONFIG_RELEASE" : "LLVM_CMAKE_CONFIG_DEBUG"
    }

    if ($CI)
    {
        Set-CIVariable $LlvmCmakeConfigEnvVarName $LlvmCmakeConfigPath
        # We need LLVM_DIR for Linux
        Set-CIVariable "LLVM_DIR" $LlvmCmakeConfigPath
    }
    else
    {
        Write-Host "Setting $LlvmCmakeConfigEnvVarName to '$LlvmCmakeConfigPath'"
        [Environment]::SetEnvironmentVariable($LlvmCmakeConfigEnvVarName, $LlvmCmakeConfigPath, "Process")
        if (![Environment]::GetEnvironmentVariable($LlvmCmakeConfigEnvVarName, "User"))
        {
            Write-Host "Also setting $LlvmCmakeConfigEnvVarName to '$LlvmCmakeConfigPath' for the user"
            [Environment]::SetEnvironmentVariable($LlvmCmakeConfigEnvVarName, $LlvmCmakeConfigPath, "User")
        }
    }
}
