# Compiling native apps with LLVM

Besides WebAssembly, the packages can compile an app to a native executable for Windows, Linux and macOS, with LLVM instead of RyuJIT as the code generator. This page has what is different from [compiling for WebAssembly](compiling.md).

## Supported runtime identifiers

The app is compiled on a machine with the same operating system and architecture as the target. The exception is `win-x86`, which is compiled on Windows x64.

| Runtime identifier | Package | Native apps work from |
| --- | --- | --- |
| `win-x64` | `runtime.win-x64.Microsoft.DotNet.ILCompiler.LLVM` | the first release after 11.0.1-llvm.3 |
| `win-x86` | `runtime.win-x86.Microsoft.DotNet.ILCompiler.LLVM`, with the compiler of `win-x64` | the first release after 11.0.1-llvm.4; releases only |
| `linux-x64` | `runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM` | the first release after 11.0.1-llvm.3 |
| `linux-arm64` | `runtime.linux-arm64.Microsoft.DotNet.ILCompiler.LLVM` | 11.0.1-llvm.3 |
| `osx-arm64` | `runtime.osx-arm64.Microsoft.DotNet.ILCompiler.LLVM` | the first release after 11.0.1-llvm.2 that has this package |

These packages contain the compiler, the native runtime and the framework. Older versions only have the compiler, which is enough for WebAssembly but not for native apps. The build then stops with an error that names the package.

The `win-x86` package has the native runtime and the framework, without a compiler. A project does not name it: `dotnet publish -r win-x86` restores it, next to the two packages of the [example](#example). Other builds than releases don't publish it, and restore then reports that it can't find the package. There are no packages for other runtime identifiers, such as `win-arm64`, `osx-x64` and `linux-musl-x64`.

## Prerequisites

You need the .NET 11 SDK and clang 22 or later. ILC writes LLVM 22 bitcode, which an older clang may not read. The packages are tested with clang 22 (on Windows 22.1.8), not with later versions.

- **Windows:** install Visual Studio, or its Build Tools, with the workload *Desktop development with C++* (tested with 2022 and 2026), and LLVM for Windows x64 from the [LLVM releases](https://github.com/llvm/llvm-project/releases/tag/llvmorg-22.1.8) (`LLVM-22.1.8-win64.exe`, which CI uses too). The build uses `%ProgramFiles%\LLVM\bin\clang.exe` if it exists, and else the `clang` on the `PATH`. It does not look for the clang that Visual Studio can install.
- **Linux:** install clang and the LLVM tools from [apt.llvm.org](https://apt.llvm.org), for example on Ubuntu 24.04:

  ```bash
  wget https://apt.llvm.org/llvm.sh
  sudo bash llvm.sh 22
  sudo apt-get install -y llvm-22
  export PATH=/usr/lib/llvm-22/bin:$PATH
  ```

  The build uses the `clang` on the `PATH`, both to compile and to link. The runtime in the packages is built on Ubuntu 24.04, so apps may not start on distributions with an older glibc.
- **macOS:** install the Xcode command line tools, and clang with `brew install llvm@22`. Apple's own clang can't read the bitcode, so put the one of Homebrew first: `export PATH="$(brew --prefix llvm@22)/bin:$PATH"`.

To use another clang, set the MSBuild property `IlcLlvmClang` to its path.

## Example

A complete project file. Set `IlcLlvmPackageVersion` to the version of the packages, and see [Using the packages from GitHub Packages](github-packages.md) for the package source.

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <NativeCodeGen>llvm</NativeCodeGen>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM" Version="$(IlcLlvmPackageVersion)" />
    <PackageReference Include="runtime.$(NETCoreSdkPortableRuntimeIdentifier).Microsoft.DotNet.ILCompiler.LLVM" Version="$(IlcLlvmPackageVersion)" />
  </ItemGroup>

</Project>
```

Publish it for the machine you are on:

```bash
dotnet publish -r linux-x64 -c Release
```

On Windows x64, `-r win-x86` builds a 32-bit app from the same project. It needs the x86 build tools of Visual Studio, which the workload *Desktop development with C++* installs.

The executable is in `bin/Release/net11.0/<RID>/publish/`. Without `NativeCodeGen`, the SDK compiles the app with its own compiler, which uses RyuJIT.

CI publishes and runs [this project](../../eng/pipelines/runtimelab/native-hello/NativeHello.csproj) in a clean Ubuntu container with only the prerequisites above.
