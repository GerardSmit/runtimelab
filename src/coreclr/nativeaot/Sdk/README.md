Compiles .NET apps with NativeAOT and LLVM to WebAssembly (`browser-wasm`, `wasi-wasm`) and to native Windows, Linux and macOS apps, and to homebrew for game consoles. This is not an official Microsoft package.

You need the .NET 11 SDK. `MyApp.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/{VERSION}">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
```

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

| Target | Compiled on | What else to install |
| --- | --- | --- |
| `wasi-wasm` | `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64` | nothing: the first publish downloads the WASI SDK |
| `browser-wasm` | the same | [Emscripten](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/prerequisites.md) |
| `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64` | the target itself | [the C++ tools of the platform](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/native-targets.md#prerequisites) |
| `win-x86` | `win-x64` | the same |
| `nds`, `3ds`, `gamecube`, `wii`, `wiiu`, `psp`, `vita` | the first four | [the open toolchain of the console](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/consoles.md) |

[Documentation](https://github.com/GerardSmit/runtimelab/blob/feature/NativeAOT-LLVM/docs/using-nativeaot/README.md) and [issues](https://github.com/GerardSmit/runtimelab/issues)
