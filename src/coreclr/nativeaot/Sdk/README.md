Compiles .NET apps with NativeAOT and LLVM to WebAssembly (`browser-wasm`, `wasi-wasm`) and to native Windows, Linux and macOS apps, and to homebrew for game consoles. This is not an official Microsoft package.

You need the .NET 11 SDK. With these two files, `dotnet publish` uses LLVM for every target, also for native Windows, Linux and macOS apps.

`MyApp.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/{VERSION}">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

`Program.cs`:

```csharp
Console.WriteLine("Hello from LLVM");
```

To keep the SDK that a project has, such as `Microsoft.NET.Sdk.Web`, add this one to it:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <Sdk Name="GerardSmit.NativeAOT.LLVM" Version="{VERSION}" />
```

To use LLVM for less, add one of these lines to the `PropertyGroup`. The other targets then get the NativeAOT compiler of .NET, which uses RyuJIT:

```xml
<!-- LLVM only for WASI and the browser. -->
<NativeCodeGen Condition="!$(RuntimeIdentifier.EndsWith('-wasm'))">ryujit</NativeCodeGen>

<!-- RyuJIT everywhere, so no WebAssembly and no consoles. -->
<NativeCodeGen>ryujit</NativeCodeGen>
```

[Choosing the compiler](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/compiling.md#choosing-the-compiler) has the details, also for publishing a normal .NET app for the other targets.

Publish it:

```
dotnet publish -r wasi-wasm
wasmtime run bin/Release/net11.0/wasi-wasm/publish/MyApp.wasm
```

The SDK references the compiler and the runtime for the target. `dotnet build` and `dotnet run` work as with the .NET SDK.

| SDK | Builds on | For |
| --- | --- | --- |
| `GerardSmit.NativeAOT.LLVM` | `Microsoft.NET.Sdk` | console apps and libraries |
| `GerardSmit.NativeAOT.LLVM.Web` | `Microsoft.NET.Sdk.Web` | ASP.NET Core apps |
| `GerardSmit.NativeAOT.LLVM.BlazorWebAssembly` | `Microsoft.NET.Sdk.BlazorWebAssembly` | Blazor WebAssembly apps |

Kestrel does not run on WASI and in the browser, so an ASP.NET Core app uses [the server of its host](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/aspnetcore-server.md) there. It gets that by itself.

| Target | Compiled on | What else to install |
| --- | --- | --- |
| `wasi-wasm` | `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64` | nothing: the restore gets the WASI SDK |
| `browser-wasm` | the same | nothing: the restore gets [Emscripten](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/prerequisites.md#emscripten-sdk). On Linux, Python 3 |
| `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64` | the target itself | nothing for LLVM: the restore gets clang. To link, [the C++ tools of the platform](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/native-targets.md#prerequisites) |
| `win-x86` | `win-x64` | the same |
| `linux-x64`, `linux-arm64` | `win-x64` | nothing: the restore gets clang and [Zig](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/native-targets.md#publishing-for-linux-from-windows) |
| `linux-arm`, `linux-armv6` | `linux-x64`, `win-x64` | nothing: the restore gets clang and Zig. [32-bit ARM](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/native-targets.md#32-bit-arm-linux-linux-arm-and-linux-armv6), tested in QEMU only |
| `nds`, `3ds`, `gamecube`, `wii`, `wiiu`, `psp`, `vita`, `wince` | the first four | [the open toolchain of the console](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/consoles.md) |

[Documentation](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/README.md) and [issues](https://github.com/GerardSmit/runtimelab/issues)
