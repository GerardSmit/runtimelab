# NativeAOT-LLVM

Compiles .NET 11 apps ahead of time with [LLVM](https://llvm.org), to WebAssembly and to native executables.

- **WebAssembly**: browsers, Node.js, Cloudflare Workers, and WASI hosts such as Wasmtime
- **Native**: Windows, Linux and macOS
- **[Consoles](docs/using-nativeaot/consoles.md)** (experimental): Nintendo DS, 3DS, Switch, GameCube, Wii and Wii U, PSP and PS Vita

The result is one module or executable without a JIT, with only the code that the app uses.

This is an experimental fork of the .NET runtime, based on its NativeAOT-LLVM branch. It is not an official Microsoft product.

> [!IMPORTANT]
> **This fork is primarily maintained by AI.** Its changes don't get the careful human review that the original project gives them, and the code quality is not at the same level. For that, see the original: [NativeAOT-LLVM in dotnet/runtimelab](https://github.com/dotnet/runtimelab/tree/feature/NativeAOT-LLVM).
>
> Automated tests run on the changes, and the fork is used in real games, such as [Cubematica](https://cubematica.com/play/). Bugs can still slip through, so test your own app well before you rely on it.

## Getting started

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download). Create a folder with the two files below. `dotnet publish` then uses LLVM for every target, also for native Windows, Linux and macOS apps.

`MyApp.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">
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
  <Sdk Name="GerardSmit.NativeAOT.LLVM" Version="11.0.1-llvm.6" />
```

To use LLVM for less, add one of these lines to the `PropertyGroup`. The other targets then get the NativeAOT compiler of .NET, which uses RyuJIT:

```xml
<!-- LLVM only for WASI and the browser. -->
<NativeCodeGen Condition="!$(RuntimeIdentifier.EndsWith('-wasm'))">ryujit</NativeCodeGen>

<!-- RyuJIT everywhere, so no WebAssembly and no consoles. -->
<NativeCodeGen>ryujit</NativeCodeGen>
```

[Choosing the compiler](docs/using-nativeaot/compiling.md#choosing-the-compiler) has the details, also for publishing a normal .NET app for the other targets.

Publish it for a target:

```bash
dotnet publish -r wasi-wasm
wasmtime run bin/Release/net11.0/wasi-wasm/publish/MyApp.wasm

dotnet publish -r browser-wasm
node bin/Release/net11.0/browser-wasm/publish/MyApp.js

dotnet publish -r win-x64

dotnet publish -r nds
```

`dotnet build` and `dotnet run` work as with the normal .NET SDK. Only `dotnet publish` uses LLVM.

| SDK | For |
| --- | --- |
| `GerardSmit.NativeAOT.LLVM` | Console apps and libraries |
| `GerardSmit.NativeAOT.LLVM.Web` | ASP.NET Core apps |
| `GerardSmit.NativeAOT.LLVM.BlazorWebAssembly` | Blazor WebAssembly apps |

Kestrel does not run on WASI and in the browser, so an ASP.NET Core app uses the server of its host there. With 11.0.1-llvm.6, `Program.cs` has to name that server, or each request gets status 500. In releases after 11.0.1-llvm.6, an app from `dotnet new web` works as it is. [ASP.NET Core on a WebAssembly host](docs/using-nativeaot/aspnetcore-server.md) has a program that runs on all targets, and the `wasmtime serve` command for it.

See the [releases](https://github.com/GerardSmit/runtimelab/releases) for the newest version, and [Setup without the SDKs](docs/using-nativeaot/manual-setup.md) for projects that can't use them.

## Targets

| Runtime identifier | Compile on | Install |
| --- | --- | --- |
| `wasi-wasm` | Windows x64, Linux x64 or ARM64, macOS ARM64 | Nothing: the restore gets the WASI SDK |
| `browser-wasm` | The same | Nothing: the restore gets [Emscripten](docs/using-nativeaot/prerequisites.md#emscripten-sdk). On Linux, Python 3 |
| `win-x64` | Windows x64 | [Visual Studio C++ tools](docs/using-nativeaot/native-targets.md#prerequisites) |
| `win-x86` | Windows x64 | The same |
| `linux-x64`, `linux-arm64` | The same platform | [A C++ compiler](docs/using-nativeaot/native-targets.md#prerequisites), such as `g++` |
| `linux-x64`, `linux-arm64` | Windows x64 | Nothing: [the restore gets Zig](docs/using-nativeaot/native-targets.md#publishing-for-linux-from-windows), which links |
| `linux-arm`, `linux-armv6` | Linux x64 or Windows x64 | Nothing: the restore gets Zig. [32-bit ARM](docs/using-nativeaot/native-targets.md#32-bit-arm-linux-linux-arm-and-linux-armv6), tested in QEMU only |
| `osx-arm64` | The same platform | [Xcode command line tools](docs/using-nativeaot/native-targets.md#prerequisites) |

### Consoles

These are experimental, and for homebrew. The project file is the same, and each link says what to install for that console:

| Runtime identifier | Console | Result |
| --- | --- | --- |
| `nds` | [Nintendo DS](docs/using-nativeaot/consoles.md#nintendo-ds) | `.nds` |
| `3ds` | [Nintendo 3DS](docs/using-nativeaot/consoles.md#nintendo-3ds) | `.3dsx` |
| `gamecube`, `wii` | [GameCube and Wii](docs/using-nativeaot/consoles.md#gamecube-and-wii) | `.dol` |
| `wiiu` | [Wii U](docs/using-nativeaot/consoles.md#wii-u) | `.rpx` |
| `psp` | [PSP](docs/using-nativeaot/consoles.md#psp) | `EBOOT.PBP` |
| `vita` | [PS Vita](docs/using-nativeaot/consoles.md#ps-vita) | `.vpk` |
| `wince` | [Windows CE](docs/using-nativeaot/consoles.md#windows-ce) (Pocket PC, Windows Mobile) | `.exe` |

A program with `Main` and `Console.WriteLine` needs no C code. [Making a game](docs/using-nativeaot/consoles.md#making-a-game) shows how to use C code and libraries, and [Drawing](docs/using-nativeaot/consoles.md#drawing) how to put something on the screen. [samples/ConsoleGame](samples/ConsoleGame/README.md) is a small game that publishes for all of them. The [Switch](docs/using-nativeaot/consoles.md#nintendo-switch) works too, but has no package yet.

## What works

### WASI

| | Preview 1 | Preview 2 (default) | Preview 3 (experimental) |
| --- | --- | --- | --- |
| `WasiVersion` | `p1` | `p2` | `p3` |
| Async `Main`, timers | Yes | Yes | Yes |
| `HttpClient` | No | Yes | Yes |
| TCP and UDP sockets, DNS | No | Yes | Yes |
| ASP.NET Core server | No | Yes | Yes, with many requests per instance |
| Blocking waits, such as `Task.Wait` | Only with threads | No, use `await` | In `Main` and async exports |
| Threads (`new Thread`) | [Yes, experimental](docs/using-nativeaot/wasi-threads.md) | No, throws | No, throws |
| `Task.Run` and the thread pool | Yes | Yes, on the one thread | Yes, on the one thread |

- [C# bindings from WIT files](docs/using-nativeaot/interop.md#wit-bindings-on-wasi), by a source generator. On preview 3 also for async functions, streams and futures.
- [Configuration and key-value storage](docs/using-nativeaot/compiling.md#wasi-host-services) of the host, as `IConfiguration` and `IDistributedCache`.

### Browser, Node.js and Cloudflare Workers

- [Blazor WebAssembly](docs/using-nativeaot/blazor.md), also as the client of a Blazor Web App.
- `[JSImport]` and `[JSExport]`, with the `dotnet.js` API.
- [Threads](docs/using-nativeaot/github-packages.md#managed-threads-on-webassembly) on web workers.
- Blocking waits in `Main`, with JavaScript Promise Integration (`WasmEnableJspi`).
- [Cloudflare Workers](docs/using-nativeaot/workers.md), with the configuration for Wrangler.

### ASP.NET Core

- [Minimal APIs, routing and Razor components](docs/using-nativeaot/aspnetcore-server.md) in Node.js, Cloudflare Workers and WASI hosts (`wasmtime serve`). The host owns the connections, so there is no Kestrel.
- [Server-side rendering of Blazor components](docs/using-nativeaot/blazor-ssr.md). Blazor Server also runs in Node.js.

### Native apps

- Executables, shared libraries and static libraries for [Windows, Linux and macOS](docs/using-nativeaot/native-targets.md).
- Link-time optimization, on by default on Windows x64.
- Hardware intrinsics for x86, x64 and ARM64.

### Everywhere

- WebAssembly SIMD, and SSE, AVX or NEON on native targets, for `Span<T>`, `Vector<T>` and the string methods.
- Exceptions with stack traces, also with line numbers.
- [P/Invoke, static linking of native libraries, and exports](docs/using-nativeaot/interop.md) for other languages.
- Debug information for LLDB, Visual Studio and the browser.

## Size

The download of two browser apps in KiB, compressed with brotli:

| | Request handler with `HttpClient` and JSON | Blazor template |
| --- | ---: | ---: |
| WebAssembly runtime of the .NET SDK | 2,013 | 2,652 |
| NativeAOT-LLVM | 1,793 | 3,004 |
| NativeAOT-LLVM, all size options | 672 | 1,591 |

These are older measurements, and newer versions are smaller. [Reducing the download size](docs/using-nativeaot/browser-size.md) has the options and what each one costs.

## Common settings

Settings are MSBuild properties, in the project file or on the command line (`-p:Name=value`).

| Property | What it does |
| --- | --- |
| `OptimizationPreference` | `Speed` or `Size`. Without it, a balance of the two |
| `InvariantGlobalization` | `true` leaves out the culture data: the largest saving on WebAssembly |
| `StackTraceSupport` | `false` leaves the method names out of stack traces |
| `WasiVersion` | `p1`, `p2` (default) or `p3` |
| `WasmEnableThreads` | `true` for managed threads on WebAssembly |
| `WasmCloudflareWorkers` | `true` for a Cloudflare Worker, with small defaults |
| `NativeDebugSymbols` | `true` for debug information in a release build |

[All settings](docs/using-nativeaot/settings.md) has the complete list, with the defaults.

## Limitations

- As with [Native AOT in general](docs/using-nativeaot/limitations.md), an app can't load assemblies or generate code at run time, and only has reflection for what the compiler kept.
- Without threads, blocking waits throw on WebAssembly, except as described above. Use `await`.
- WebAssembly has hashes, HMAC, random numbers and AES. RSA, elliptic curves, certificates, `SslStream` and AES-GCM are missing. HTTPS works through `HttpClient`.
- There are no packages for Windows ARM64, macOS x64 and musl (Alpine).

## Documentation

- [Using NativeAOT-LLVM](docs/using-nativeaot/README.md): all guides
- [All settings](docs/using-nativeaot/settings.md)
- [Packages, releases and nightly builds](docs/using-nativeaot/github-packages.md)
- [Samples](samples)
- [Making an app for a console](docs/using-nativeaot/consoles.md)
- [Building this repository](docs/workflow/building/coreclr/nativeaot.md), and the [native](docs/workflow/building/coreclr/nativeaot-llvm.md) and [console](docs/workflow/building/coreclr/nativeaot-llvm-embedded.md) targets

## Feedback

Report bugs and ideas in the [issues](https://github.com/GerardSmit/runtimelab/issues) of this repository. Please don't report them to Microsoft: this fork is not theirs.

## Thanks

This fork only exists because of the excellent work of [SingleAccretion](https://github.com/SingleAccretion), [yowl](https://github.com/yowl) and the other contributors to NativeAOT-LLVM. They designed and built the LLVM compiler for .NET that everything here is based on. The quality of their work is what made it possible to add so much on top of it. Thank you!

## License

[MIT](LICENSE.TXT), like the .NET runtime. See also the [third-party notices](THIRD-PARTY-NOTICES.TXT).
