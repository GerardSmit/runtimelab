# Compiling native apps with LLVM

Besides WebAssembly, the packages can compile an app to a native executable for Windows, Linux and macOS, with LLVM instead of RyuJIT as the code generator. This page has what is different from [compiling for WebAssembly](compiling.md).

## Supported runtime identifiers

The app is compiled on a machine with the same operating system and architecture as the target. The exception is `win-x86`, which is compiled on Windows x64.

| Runtime identifier | Package | Native apps work from |
| --- | --- | --- |
| `win-x64` | `GerardSmit.NativeAOT.LLVM.Runtime.win-x64` | the first release after 11.0.1-llvm.3 |
| `win-x86` | `GerardSmit.NativeAOT.LLVM.Runtime.win-x86`, with the compiler of `win-x64` | the first release after 11.0.1-llvm.4; releases only |
| `linux-x64` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-x64` | the first release after 11.0.1-llvm.3 |
| `linux-arm64` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-arm64` | 11.0.1-llvm.3 |
| `osx-arm64` | `GerardSmit.NativeAOT.LLVM.Runtime.osx-arm64` | the first release after 11.0.1-llvm.2 that has this package |

The [MSBuild SDK](compiling.md#create-the-project) references them. These packages contain the compiler, the native runtime and the framework. Older versions only have the compiler, which is enough for WebAssembly but not for native apps. The build then stops with an error that names the package.

The `win-x86` package has the native runtime and the framework, without a compiler. A project does not name it: `dotnet publish -r win-x86` restores it, next to the compiler for Windows x64. Other builds than releases don't publish it, and restore then reports that it can't find the package. There are no packages for other runtime identifiers, such as `win-arm64`, `osx-x64` and `linux-musl-x64`.

## Prerequisites

You need the .NET 11 SDK, and what the NativeAOT compiler of .NET needs to link an app:

- **Windows:** Visual Studio, or its Build Tools, with the workload *Desktop development with C++* (tested with 2022 and 2026).
- **Linux:** a C++ compiler with its library, `gcc` or `clang` of any version, for example on Ubuntu 24.04:

  ```bash
  sudo apt-get install g++
  ```

  The runtime in the packages is built on Ubuntu 24.04, so apps may not start on distributions with an older glibc.
- **macOS:** the Xcode command line tools.

### Clang

ILC writes LLVM bitcode, and clang compiles it. The MSBuild SDK gets clang 22 from nuget.org, as the package `GerardSmit.NativeAOT.LLVM.Clang.22.<host>`. It has the unchanged clang of the [LLVM releases](https://github.com/llvm/llvm-project/releases/tag/llvmorg-22.1.8), and on Windows also the linker for link-time optimization. The download has 69 MB on Windows, 90 MB on Linux x64, 117 MB on Linux ARM64 and 60 MB on macOS. NuGet keeps it in its package folder for all projects, and only a restore for a native target gets it.

To use another clang, set the MSBuild property `IlcLlvmClang` to its path. An installed clang is not used otherwise, so that the result is the same on every machine.

A project that [references the packages itself](manual-setup.md), or sets `IlcLlvmClangDownload` to `false`, needs an installed clang of version 22 or later. The build stops with the error `NAOTLLVM019` when it finds an older one. It is tested with clang 22, not with later versions.

- **Windows:** install LLVM for Windows x64 (`LLVM-22.1.8-win64.exe`) from the [LLVM releases](https://github.com/llvm/llvm-project/releases/tag/llvmorg-22.1.8). The build uses `%ProgramFiles%\LLVM\bin\clang.exe` if it exists, and else the `clang` on the `PATH`. It does not look for the clang that Visual Studio can install.
- **Linux:** the build uses the `clang` on the `PATH`, or else `/usr/lib/llvm-22/bin/clang`, where the packages of [apt.llvm.org](https://apt.llvm.org) for Debian and Ubuntu put it:

  ```bash
  wget https://apt.llvm.org/llvm.sh
  sudo bash llvm.sh 22
  ```
- **macOS:** `brew install llvm@22`. Apple's own clang can't read the bitcode, so the build looks for the one of Homebrew.

Link-time optimization (`IlcLlvmLto`) is on by default for `win-x64`. On Linux and macOS it is off, and it also needs a clang 22 on the `PATH` with `lld`, which then links the app.

## Example

A complete project file:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>

</Project>
```

Publish it for the machine you are on:

```bash
dotnet publish -r linux-x64 -c Release
```

On Windows x64, `-r win-x86` builds a 32-bit app from the same project. It needs the x86 build tools of Visual Studio, which the workload *Desktop development with C++* installs.

The executable is in `bin/Release/net11.0/<RID>/publish/`. With `<NativeCodeGen>ryujit</NativeCodeGen>`, the app is compiled with the NativeAOT compiler of .NET instead, which uses RyuJIT: see [Choosing the compiler](compiling.md#choosing-the-compiler). A project can also [reference the packages itself](manual-setup.md).

CI publishes and runs [this project](../../eng/pipelines/runtimelab/native-hello/NativeHello.csproj) in a clean Ubuntu container with only the prerequisites above.
