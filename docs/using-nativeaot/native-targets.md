# Compiling native apps with LLVM

Besides WebAssembly, the packages can compile an app to a native executable for Windows, Linux and macOS, with LLVM instead of RyuJIT as the code generator. This page has what is different from [compiling for WebAssembly](compiling.md).

## Supported runtime identifiers

The app is compiled on a machine with the same operating system and architecture as the target. The exceptions are `win-x86`, which is compiled on Windows x64, [Linux, which can be published from Windows](#publishing-for-linux-from-windows), and [32-bit ARM Linux](#32-bit-arm-linux-linux-arm-and-linux-armv6), which is compiled on Linux x64 or Windows x64.

| Runtime identifier | Package | Native apps work from |
| --- | --- | --- |
| `win-x64` | `GerardSmit.NativeAOT.LLVM.Runtime.win-x64` | the first release after 11.0.1-llvm.3 |
| `win-x86` | `GerardSmit.NativeAOT.LLVM.Runtime.win-x86`, with the compiler of `win-x64` | the first release after 11.0.1-llvm.4; releases only |
| `linux-x64` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-x64` | the first release after 11.0.1-llvm.3 |
| `linux-arm64` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-arm64` | 11.0.1-llvm.3 |
| `osx-arm64` | `GerardSmit.NativeAOT.LLVM.Runtime.osx-arm64` | the first release after 11.0.1-llvm.2 that has this package |
| `linux-arm` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-arm`, with the compiler of the machine that publishes | the first release after 11.0.1-llvm.6; releases only |
| `linux-armv6` | `GerardSmit.NativeAOT.LLVM.Runtime.linux-armv6`, with the compiler of the machine that publishes | the first release after 11.0.1-llvm.6; releases only |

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

ILC writes LLVM bitcode, and clang compiles it. The MSBuild SDK gets clang 22 from nuget.org, as the package `GerardSmit.NativeAOT.LLVM.Clang.22.<host>`. It has the unchanged clang of the [LLVM releases](https://github.com/llvm/llvm-project/releases/tag/llvmorg-22.1.8), and on Windows also the linker for link-time optimization and `llvm-objcopy`. The download has 69 MB on Windows, 90 MB on Linux x64, 117 MB on Linux ARM64 and 60 MB on macOS. NuGet keeps it in its package folder for all projects, and only a restore for a native target gets it.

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

## Publishing for Linux from Windows

With the MSBuild SDK, `dotnet publish -r linux-x64` and `-r linux-arm64` work on Windows x64 with nothing to install:

```powershell
dotnet publish -r linux-x64
```

clang compiles the app, and [Zig](https://ziglang.org) links it. Zig brings the linker and the libraries of glibc, so no Linux toolchain or sysroot is needed. It comes from the package [`Vezel.Zig.Toolsets.win-x64`](https://www.nuget.org/packages/Vezel.Zig.Toolsets.win-x64), which is not made by the Zig project; the SDK asks for one exact version of it. The download has 98 MB, and unpacked it has 400 MB. Only a restore for Linux on another operating system gets it.

The app is different from one that is published on Linux:

- It runs on glibc 2.38 or later, such as Ubuntu 24.04, as the runtime libraries of the packages need that. `IlcLlvmZigGlibcVersion` sets the version that Zig links for, which can only be newer.
- Zig links the C++ library of LLVM into the app, so the app does not need `libstdc++`. It is a few percent larger.
- ICU and OpenSSL are loaded at run time, as usual, so the target system needs them.
- Windows has no file permission for programs: run `chmod +x` on the app after copying it to Linux.

`IlcLlvmLto` works, `full` or `thin`. `StripSymbols` works too. `StaticExecutable`, `StaticOpenSslLinking` and `StaticICULinking` are not supported, and stop the build with the error `NAOTLLVM030`. There are no packages for `linux-musl-x64` and `linux-musl-arm64`, on any host: from Windows the publish stops with `NAOTLLVM031`.

To use an installed Zig, set the property `IlcLlvmZig` to its path; it needs the LLVM version of the clang, 22, for link-time optimization. Set `IlcLlvmZigDownload` to `false` to not use Zig. The SDK also leaves Zig out if the project sets `CppCompilerAndLinker` or `SysRoot`, to link with a toolchain of its own.

## 32-bit ARM Linux (linux-arm and linux-armv6)

| Runtime identifier | Processor | For example |
| --- | --- | --- |
| `linux-armv6` | ARMv6 with VFPv2, hardware floating point | Raspberry Pi 1 and Zero |
| `linux-arm` | ARMv7 with VFPv3, hardware floating point, as in the NativeAOT compiler of .NET | Raspberry Pi 2 and later with a 32-bit system |

**Both have only run in QEMU, emulating an ARM1176 and a Cortex-A7, not on a board.**

With the MSBuild SDK, publish on Linux x64 or Windows x64 with nothing to install:

```powershell
dotnet publish -r linux-armv6
```

Copy the executable to the board, run `chmod +x` on it if it was published on Windows, and start it. Zig links the app, as for [Linux from Windows](#publishing-for-linux-from-windows), also when you publish on Linux.

The app needs:

- glibc 2.36 or later, as in Debian and Raspberry Pi OS "bookworm".
- ICU and OpenSSL, unless the app does not use them. `InvariantGlobalization` removes the need for ICU.

What to know:

- Use `linux-arm` on ARMv7 and newer processors. A `linux-armv6` app runs there too, but its memory barriers are instructions that those processors deprecate, and a 64-bit ARM kernel traps and emulates them.
- A `linux-armv6` app has ARMv6 instructions and VFPv2 only, no Thumb-2 and no NEON. `System.Runtime.Intrinsics` has no hardware acceleration on either target.
- There is no background garbage collection, as with the NativeAOT compiler of .NET.
- Exceptions use the emulated model of the LLVM code generator, so a throw costs more than with RyuJIT.
- `StaticExecutable`, `StaticOpenSslLinking` and `StaticICULinking` are not supported.

## Example

A complete project file:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>

</Project>
```

And a `Program.cs`:

```csharp
Console.WriteLine("Hello from LLVM");
```

Publish it for the machine you are on:

```bash
dotnet publish -r linux-x64 -c Release
```

On Windows x64, `-r win-x86` builds a 32-bit app from the same project. It needs the x86 build tools of Visual Studio, which the workload *Desktop development with C++* installs.

The executable is in `bin/Release/net11.0/<RID>/publish/`. With `<NativeCodeGen>ryujit</NativeCodeGen>`, the app is compiled with the NativeAOT compiler of .NET instead, which uses RyuJIT: see [Choosing the compiler](compiling.md#choosing-the-compiler). A project can also [reference the packages itself](manual-setup.md).

CI publishes and runs [this project](../../eng/pipelines/runtimelab/native-hello/NativeHello.csproj) in a clean Ubuntu container with only the prerequisites above.
