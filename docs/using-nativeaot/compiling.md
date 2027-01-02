# Compiling with NativeAOT-LLVM

The compiler runs on Windows x64, Linux x64, Linux arm64 and macOS arm64. This document is about WebAssembly; see [Compiling native apps with LLVM](native-targets.md) for Windows, Linux and macOS apps, and [Making an app for a console](consoles.md) for the Nintendo DS, PSP and others.

This document explains how to compile and publish your project using NativeAOT-LLVM toolchain. First, please _ensure that [pre-requisites](prerequisites.md) are installed_. If you are starting a new project, you may find the [samples](../../samples) useful.

## Create the project

The MSBuild SDK `GerardSmit.NativeAOT.LLVM` builds on the one of .NET, selects the LLVM compiler for `dotnet publish`, and brings the packages that the target needs, from [nuget.org](https://www.nuget.org/packages/GerardSmit.NativeAOT.LLVM). A project file needs nothing else, and `ImplicitUsings` is only for a shorter program:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

With it, this is a complete `Program.cs`:

```csharp
Console.WriteLine("Hello from LLVM");
```

There is one for each kind of project:

| SDK | In place of |
| --- | --- |
| `GerardSmit.NativeAOT.LLVM` | `Microsoft.NET.Sdk` |
| `GerardSmit.NativeAOT.LLVM.Web` | `Microsoft.NET.Sdk.Web`, for [ASP.NET Core apps](aspnetcore-server.md) |
| `GerardSmit.NativeAOT.LLVM.BlazorWebAssembly` | `Microsoft.NET.Sdk.BlazorWebAssembly`, for [Blazor apps](blazor.md) |

For several projects, the version can be in one place, the `global.json` of the repository. The projects then name the SDK without a version:

```json
{
  "msbuild-sdks": {
    "GerardSmit.NativeAOT.LLVM": "11.0.1-llvm.6",
    "GerardSmit.NativeAOT.LLVM.Web": "11.0.1-llvm.6"
  }
}
```

### Adding it to another SDK

A project can also keep its SDK and add this one after it. There is one package for all kinds of projects then: it sees that the project uses `Microsoft.NET.Sdk.Web` or `Microsoft.NET.Sdk.BlazorWebAssembly`, and does what its own SDK for them does.

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <Sdk Name="GerardSmit.NativeAOT.LLVM" Version="11.0.1-llvm.6" />

  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

- Without `Version`, it comes from `global.json`, as above.
- `<Import Project="Sdk.props" Sdk="GerardSmit.NativeAOT.LLVM" Version="11.0.1-llvm.6" />` at the top of the project does the same, and can have a `Condition`. In a `Directory.Build.props`, it adds the SDK to all projects of the folder.
- With several target frameworks, such as `net10.0;net11.0`, only `net11.0` uses LLVM.
- The SDK of .NET has to come first. In the other order, MSBuild warns that it imports the same file twice (`MSB4011`).
- A project that sets `BeforeMicrosoftNETSdkTargets` itself has to keep what is in it, `$(BeforeMicrosoftNETSdkTargets);My.targets`, or else it gets the error `NAOTLLVM014`. In a `Directory.Build.props`, any value works.

### Choosing the compiler

By default, `dotnet publish` uses LLVM for every target that the packages have, also for native Windows, Linux and macOS apps. A project can use less of it:

- **LLVM only for WASI and the browser.** The other targets get the NativeAOT compiler of .NET, which uses RyuJIT:

  ```xml
  <NativeCodeGen Condition="!$(RuntimeIdentifier.EndsWith('-wasm'))">ryujit</NativeCodeGen>
  ```

- **No LLVM.** .NET has no NativeAOT compiler for WebAssembly and the consoles, so this is only for the other targets:

  ```xml
  <NativeCodeGen>ryujit</NativeCodeGen>
  ```

- **NativeAOT only for WASI and the browser.** For the other targets, `dotnet publish` makes a normal .NET app, with or without `-r`:

  ```xml
  <PublishAot Condition="!$(RuntimeIdentifier.EndsWith('-wasm'))">false</PublishAot>
  ```

For a native app, LLVM is mostly about speed. In [our benchmarks](https://github.com/GerardSmit/runtimelab/issues/498) on Windows x64, with `OptimizationPreference=Speed`, its code takes 0.75 times as long as that of RyuJIT on average (geometric mean): loops over arrays and sorting gain the most, and LINQ is about 15% slower. RyuJIT makes a smaller file, 1.1 MB instead of 1.6 MB for a "Hello World" on Windows x64, and does not need [clang](native-targets.md#prerequisites).

### What the SDK sets

The project can set each of these itself:

- `PublishAot` is `true` for `net11.0`, so `dotnet publish` compiles the app ahead of time, also without `-r`.
- `NativeCodeGen` is `llvm` for `browser-wasm`, `wasi-wasm` and the [native targets](native-targets.md) of the packages. For other targets, the app gets the NativeAOT compiler of .NET, with the warning `NAOTLLVM013`.
- `MSBuildEnableWorkloadResolver` is `false`: the compiler does not come from the `wasm-tools` workload, which .NET asks for otherwise. Next to another SDK, this is only for the targets that use LLVM, so that workloads work for the others.
- `WasiAspNetCoreServer` (`wasi-wasm`) and `DotNetJsApi` (`browser-wasm`) are `true` in web projects, whose requests come from [the host](aspnetcore-server.md).

For `browser-wasm`, the SDK also gets [Emscripten](prerequisites.md#emscripten-sdk), unless the environment variable `EMSDK` names an installed one. The threaded runtime comes with `WasmEnableThreads`, and the source generator for WIT files with `WasmWitBindings` items. The libraries have no version in the project, because they get the one of the SDK:

```xml
<PackageReference Include="GerardSmit.NativeAOT.LLVM.Wasi" />
<PackageReference Include="GerardSmit.NativeAOT.LLVM.AspNetCore" /> <!-- Only outside of web projects, which have it. -->
```

To use the packages without the SDK, see [Setting up a project by hand](manual-setup.md). When a project moves from there to the SDK, remove its references to the compiler packages (error `NAOTLLVM010`), the `KnownILCompilerPack` item and the properties of the list above.

Only `dotnet publish` uses NativeAOT; `dotnet build` and `dotnet run` work as usual. In projects of the SDK's WebAssembly workloads (Blazor WebAssembly and others), build and run keep using the SDK's Mono runtime, and its runtime pack is still restored.

## Compile and publish your app

Use the `dotnet publish` command to compile and publish your app:
```bash
> dotnet publish -r <RID> -c <Configuration>
```

where `<Configuration>` is your project configuration (such as Debug or Release) and `<RID>` is the runtime identifier reflecting your target (`browser-wasm` or `wasi-wasm`). For example, to publish the Release build of your app for `browser-wasm`, run the following command:
```bash
> dotnet publish -r browser-wasm -c Release
```

If the compilation succeeds, the native artifacts will be placed under the `bin/<Configuration>/net11.0/<RID>/publish/` path relative to your project's root directory.

* For `browser-wasm`, the output can be run via NodeJS: `node <..>/publish/YourProject.js`, or opened in a browser: `emrun <..>/publish/YourProject.html`.
* For `wasi-wasm`, the output can be run via any WASM runtime that supports WASI, e. g. `wasmtime`: `wasmtime publish/YourProject.wasm`.

## WebAssembly application configuration

By default, the build will produce a binary with debug information, which is usually quite large. If you do not need it, add `/p:DebugType=none` to the publish command line.

Another large contributor to the size is globalization support (ICU data and code). You can opt out by setting the [`InvariantGlobalization`](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/globalization) MSBuild property to `true`.

Additionally, NativeAOT-LLVM supports the following properties:
- `WasmHtmlTemplate`: specifies path to the HTML template within which the WASM application will be embedded. An example of a minimal template can be found in the Emscripten repo: https://github.com/emscripten-core/emscripten/blob/main/src/shell_minimal.html
- `WasmEnableExceptionHandling`: `true` uses WebAssembly exceptions for .NET exceptions. It is the default for `browser-wasm`, and for `wasi-wasm` with `WasiVersion=p3`. `false`, the default for WASI preview 1 and 2, uses a fallback: Emscripten's JavaScript exceptions on the browser, which are larger and slower, and emulated exceptions on WASI.
  - On WASI, WebAssembly exceptions make modules about 1% smaller, and 2 to 3% with `OptimizationPreference=Size`. After gzip, that is nothing by default and 1 to 2% with `Size`. Startup takes as long, and code that does not throw is about as fast. Throwing is slower: throwing and catching an exception takes about 4 times as long (0.6 instead of 0.15 microseconds on a fast machine), and up to 8 times when it passes many `finally` blocks.
  - So on WASI, set this to `true` for an app that is optimized for size, rarely throws and only runs on engines that support it. Set it to `false` with `WasiVersion=p3` for an app that throws exceptions all the time.
  - The engine has to support the standardized instructions (`exnref`). These run them without a flag: Wasmtime 47, WasmEdge 0.16, the `wasmer` command line 7.0, current releases of Node.js 22 and later, and newer versions of these. Wasmtime 46 and older need `-W exceptions=y`. An app that embeds Wasmer or wazero has to turn the feature on itself. WAMR and Wasmi do not support these instructions, and neither does jco 1.3.1; newer versions of jco do.
- `WasmEnableLegacyExceptionHandling`: WebAssembly exceptions use the standardized instructions (`try_table`, `throw_ref`) by default, which need Chrome 137, Firefox 131, Safari 18.4 or Node.js 24 or later. Set this to `true` to use the legacy instructions (`try`, `catch`, `rethrow`) instead, for older engines.
- `WasmPThreadPoolInitialSize`: on a threaded `browser-wasm` build (`WasmEnableThreads`), the number of web workers loaded for threads before `Main` runs, as a number or a JavaScript expression. The `pthreadPoolInitialSize` of the `dotnet.js` config takes precedence. A browser starts a web worker only once the main thread returns to its event loop, and `Main` runs on the main thread, so the threads which are running at the same time while `Main` waits need a loaded worker each. The default has room for the threads of the thread pool (up to its maximum, 10 by default, or its minimum, `ThreadPoolMaxThreads` and `ThreadPoolMinThreads`) and the runtime's own; an app that starts threads of its own and waits for them on the main thread adds those. A thread which ended gives its worker back even while `Main` waits. A thread which finds no loaded worker waits for one, and starts once another thread ends (an idle thread pool thread does after 20 seconds) or the main thread returns to its event loop; the console shows a warning the first time. The pool keeps `pthreadPoolUnusedSize` (1 by default) more workers loading for threads started later.
- `WasmProcessorCount`: the number of processors that `Environment.ProcessorCount` reports on `wasi-wasm`, which has no API for it (1 without this property). A threaded build (`WasmEnableThreads`) reports 4 by default. `DOTNET_PROCESSOR_COUNT` overrides it at run time. The runtime can't create more threads than the host allows: the number is what the app assumes, not a measurement.
- `WasiVersion` (`wasi-wasm`): the WASI version of the app. Upstream .NET has no property for it.
  - `p2` (the default): a component for WASI preview 2 (`wasm32-wasip2`), as `wasmtime run` and other component hosts run it.
  - `p1`: a core module for WASI preview 1 (`wasm32-wasip1`), for hosts that only run preview 1, such as Node.js (`node:wasi`), WAMR, Wasmer and older Wasmtime. It links the preview 1 C library of the WASI SDK with `wasm-ld`; the runtime, the native libraries and the framework are the same as for `p2`. Preview 1 has no sockets, no name resolution and no `wasi:http`, so networking fails with `SocketException` (operation not supported), and an app that uses `HttpClient` imports `wasi:http`, which a preview 1 host can't provide. The timers and the async `Main` work as on `p2`: `libWasiPreview1.a` of the package implements the preview 2 clock and poll functions that they use on preview 1. Threaded builds (`WasmEnableThreads`) are `p1` by default, since wasi-threads is only defined for preview 1. With `p3` they get [cooperative threads](wasi-threads.md#cooperative-threads-on-preview-3), and `p2` is an error.
  - `p3` (experimental): a component for WASI preview 3 (WASI 0.3), which exports the async `wasi:cli/run@0.3.0`. The event loop, with timers and the thread pool, runs on the async support of the component model instead of `wasi:io/poll`, and calls to async imports can be awaited: see [async functions, streams and futures](interop.md#async-functions-streams-and-futures). `Main`'s exit code reaches the host (its low 8 bits). It builds with the same WASI SDK as `p2`, whose C library still uses preview 2 interfaces for files and standard output, so the host has to offer both versions. Wasmtime 46 and later do so without flags, but 46 needs `-W exceptions=y` for the exceptions of a default build (see `WasmEnableExceptionHandling`); use 48 or later for a component with async exports, since older ones fail when a call to an async import outlives the export that started it. `HttpClient` uses `wasi:http` 0.3 (`wasmtime run -S http`), including the synchronous `Send`. TCP and UDP sockets use `wasi:sockets` 0.3 (`wasmtime run -S tcp -S udp -S inherit-network`), so the event loop learns at once when a connection, data or a datagram arrives. A socket that was given an option which `wasi:sockets` 0.3 does not have (such as a raw or multicast one) before it connected, listened or sent still uses the preview 2 functions of the C library. While an app waits for such a socket and timers only, it is as fast as on `p2`. In a component whose async exports the host calls, or while something else of preview 3 is pending, such as an `HttpClient` request or another socket, the event loop checks it from time to time: an answer that does not come at once can take up to 10 ms longer (about 15 ms on a Windows host). As on `p2`, the synchronous operations of `Socket`, such as `Connect` and `Receive`, are not supported without threads.
- `WasmEnableBulkMemory`, `WasmEnableSignExtension`, `WasmEnableMutableGlobals`, `WasmEnableMultivalue`, `WasmEnableReferenceTypes`: the WebAssembly features of the baseline, all `true` by default. They are in Chrome 96, Firefox 79, Safari 15, Node.js 17 and Wasmtime, and with them block copies and fills are single instructions (`memory.copy`, `memory.fill`). The build names them for the code of the application instead of relying on the default CPU of the toolchain. The prebuilt runtime libraries and the C library of the toolchain use them whatever the settings, so setting one to `false` is an experiment for the code of the application only, not a way to run on an older engine. `WasmEnableThreads` needs `WasmEnableBulkMemory`, and WebAssembly exceptions need `WasmEnableMultivalue` and `WasmEnableReferenceTypes`.
- `WasmEnableJspi` (`browser-wasm`): `true` makes the blocking waits of `Main` (`Task.Wait`, `.Result`, wait handles, `Thread.Join`, `Monitor.Wait`, contended locks, `Thread.Sleep`) on the browser's main thread return to the event loop until they end, with [JavaScript Promise Integration](https://github.com/WebAssembly/js-promise-integration) (JSPI). It needs Chrome or Edge 137, Firefox 153, Safari 27 or Node.js 25 or later (Node.js 24 with `--experimental-wasm-jspi`). Without threads, such a wait on an incomplete task otherwise throws. With `WasmEnableThreads`, the event loop that runs during a wait creates and loads the web workers of new threads, so `Main` can wait for more threads than the preloaded workers. Code that the event loop runs on the main thread while `Main` waits, such as a callback from JavaScript, can't wait itself, nor enter a lock that it already holds: both throw. With `DotNetJsApi`, only the entry point that the JS runtime starts (`runMain`, `dotnet.run()`) is asynchronous, and the loader awaits it, so the JavaScript API doesn't change; the `[JSExport]` methods and the other calls from JavaScript stay synchronous, so a blocking wait in them throws, and so does one after `Main` returned (such as in a continuation).

- `IlcLlvmLto` (`wasi-wasm`, `browser-wasm`): `full` or `thin` compiles the app with link-time optimization, so that code is optimized and inlined across the modules that are otherwise compiled separately. It is off by default on WebAssembly because it makes the module about 4 to 5 percent larger; `full` makes the code a few percent faster on average, `thin` about as fast as without. The runtime's native libraries stay as they are. Native libraries of your own that are built with `-flto` take part too, and then every P/Invoke of a function in them must have its real signature: a mismatched one, even next to a correct one, makes the calls of that function trap.

And item groups:
- `WasmComponentTypeWit`: WIT files that will be passed to the linker to define the imports and exports ('world') of the application as a component.
- `WasmWitBindings`: WIT files to generate C# bindings from, see [WIT bindings on WASI](interop.md#wit-bindings-on-wasi).

Threaded builds (`WasmEnableThreads`) use the workstation GC with background GC, as on other platforms: a full collection marks the heap on a background thread while the app's threads keep running, so they pause only briefly. The background GC thread needs a thread of its own (a web worker on the browser), and while a background GC runs, reference stores also record the pages they change. Set the [`ConcurrentGarbageCollection`](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector#background-gc) MSBuild property to `false` (or `DOTNET_gcConcurrent=0`) to make all full collections blocking. There is no server GC on WebAssembly: `ServerGarbageCollection` is ignored.

## Choosing the WASI SDK

A `wasi-wasm` app links with the C library and the linker of a [WASI SDK](prerequisites.md#wasi-sdk). Two versions are supported:

- 33 is the default for preview 1 and 2 (`WasiVersion=p1` and `p2`). It is the version that .NET itself uses, and the one that the runtime of the packages is built with.
- 35 is the default for preview 3 (`WasiVersion=p3`). It has newer versions of clang, of the linkers and of the C library: choose it for preview 1 or 2 when the app, or a native library that it links, needs them. In a preview 2 app built with 35, the process ends with `wasi:cli/exit.exit` as with 33, so that the app needs no `-S cli-exit-with-code` of wasmtime.

```xml
<PropertyGroup>
  <IlcWasiSdkVersion>35</IlcWasiSdkVersion>
</PropertyGroup>
```

The SDK is the one in `IlcWasiSdkPath`, or else in the `WASI_SDK_PATH` environment variable if it has the chosen version, or else in `WASI_SDK_PATH_<version>`, such as `WASI_SDK_PATH_35`. So two SDKs can be installed side by side, and the same settings work in a container and in CI. Without `IlcWasiSdkVersion`, a preview 1 or 2 app uses the SDK in `WASI_SDK_PATH` whatever its version is, with a warning for a version that is not supported. A preview 3 app uses it only if it is version 35.

When none of these has the SDK, the [MSBuild SDK](#create-the-project) restores it from nuget.org, as the package `GerardSmit.NativeAOT.LLVM.WasiSdk.33.<host>` or `.35.<host>`. The download has 61 to 73 MB: the package only has the part that a publish uses. Then all tools are in the NuGet cache, and `dotnet nuget locals global-packages --clear` removes them. The package has no headers for C++. To compile C++ code for the app, install the WASI SDK.

Earlier versions of the MSBuild SDK downloaded the complete WASI SDK to `.dotnet/wasi-sdk` in the user profile. That folder can be deleted when no project uses an older version or references the packages itself.

For a project that [references the packages itself](manual-setup.md), the publish downloads the complete SDK from the [releases of the WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases), checks its SHA-256 against the one in the package, and keeps it in `.dotnet/wasi-sdk` of the user profile, for all projects. This happens on Windows (x64), Linux (x64 and arm64) and macOS, and only for versions 33 and 35. The archive has 650 MB on Windows and 190 MB on Linux and macOS, and the extracted SDK needs about 1.6 GB of disk space. The cache folder can be deleted at any time: the next publish downloads again. Restore and design-time builds download nothing.

- `IlcWasiSdkDownload=false` turns both downloads off, for builds without network access. Install the SDK then as above; one that was downloaded before is still used.
- `IlcWasiSdkCacheDirectory` puts the cache of the second one somewhere else.

## WASI host services

The package `GerardSmit.NativeAOT.LLVM.Wasi` gives an application access to services of its WASI host. With the MSBuild SDK, it needs no version:

```xml
<PackageReference Include="GerardSmit.NativeAOT.LLVM.Wasi" />
```

A component imports only the interfaces that the application calls. On other platforms the calls throw `PlatformNotSupportedException`. The interfaces are experimental and need preview 2.

The package also has the source generator for `WasmWitBindings`, which writes C# bindings for WIT files: see [WIT bindings on WASI](interop.md#wit-bindings-on-wasi). For imports and exports that an app for preview 3 (`WasiVersion=p3`) declares itself, it has `WasiAsync`: see [async imports on WASI preview 3](interop.md#async-imports-on-wasi-preview-3). In apps for other versions or platforms, its methods throw `PlatformNotSupportedException`.

### Configuration

A host can pass configuration to a component through `wasi:config/store` (in Wasmtime: `-S config -S config-var=Key=Value`):

```csharp
IConfiguration configuration = new ConfigurationBuilder().AddWasiConfig().Build();
```

A `__` in a key separates configuration sections, as in the environment variable provider. The provider uses `wasi:config/store@0.2.0-rc.1`.

### Key-value storage

`WasiKeyValueCache` is an `IDistributedCache` over `wasi:keyvalue/store` (in Wasmtime: `-S keyvalue`):

```csharp
services.AddSingleton<IDistributedCache>(new WasiKeyValueCache());
```

The interface cannot expire values, so `Set` throws `NotSupportedException` for entry options with an absolute or sliding expiration. ASP.NET Core session and output caching set one, so they do not work on top of this cache. The cache uses `wasi:keyvalue/store@0.2.0-draft`.

## WebAssembly native libraries

To compile a WebAssembly native library that exports a function `Answer`:
```cs
[System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "Answer")]
public static int Answer()
{
    return 42;
}
```
```xml
<PropertyGroup>
  <OutputType>library</OutputType> <!-- In addition to the other properties. -->
</PropertyGroup>

<ItemGroup>
  <LinkerArg Include="-sEXPORTED_RUNTIME_METHODS=cwrap" />
  <LinkerArg Include="--post-js=invokeLibraryFunction.js" />
</ItemGroup>
```
```bash
> dotnet publish -r browser-wasm
```
Where `invokeLibraryFunction.js` is a Javascript file with the callback to call `Answer`, e.g.
```js
Module['onRuntimeInitialized'] = function() { 
  // Call your function
  const answer = Module.cwrap('Answer', 'number', []);
  console.log(answer())
};
```

Note that assemblies other than the one being published (e. g. those from referenced projects) need to be explicitly specified in the project file if you want their methods to be exported:
```xml
<ItemGroup>
  <UnmanagedEntryPointsAssembly Include="DependencyAssembly" />
</ItemGroup>
```

See also the [NativeLibrary sample](../../samples/NativeLibrary).

## WebAssembly module imports

Functions in other WebAssembly modules can be imported and invoked using `DllImport` and `WasmImportLinkage` e.g.
```cs
[WasmImportLinkage]
[DllImport("wasi_snapshot_preview1", EntryPoint = "random_get")]
static extern int GetRandom(byte* buf, uint size);
```
This will create an import from the `wasi_snapshot_preview1` module with the function name `random_get`.  The `import` in the WAT would look like this:
```
(import "wasi_snapshot_preview1" "random_get" (func $random_get (type 3)))
```
On `browser-wasm`, the compiler also generates the JavaScript library which Emscripten needs for such imports from other modules, so the strict link accepts them. The imports of hand-written native code (C or a native library) that the application supplies the same way when it instantiates the WebAssembly module are not known to the compiler: list their names in the `WasmImportSymbol` item group, e.g. `<WasmImportSymbol Include="MyImportedFunction" />`. Any other undefined symbol fails the link.

Note: `WasmImportLinkageAttribute` is currently only available in the nightly SDK. You can either build against the nightly SDK or you can define this attribute in your code:
```cs
namespace System.Runtime.InteropServices
{
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class WasmImportLinkageAttribute : Attribute
    {
        public WasmImportLinkageAttribute() { }
    }
}
```

This can be used to import WASI functions that are in other modules, either as the above, in WASI, `wasi_snapshot_preview1`, or in other WebAssembly modules that may be linked with [WebAssembly module linking](https://github.com/WebAssembly/module-linking).

`WasmImportLinkage` selects a host import on WebAssembly only. For the other targets (the [native LLVM targets](../workflow/building/coreclr/nativeaot-llvm.md)) the attribute has no effect: the method is an ordinary P/Invoke into the library named by `DllImport`.

## Choosing the LLVM object writer

ILC writes the compiler's own data and stubs for WebAssembly directly as a WebAssembly object file (`IlcLlvmObjectWriter=wasm`, the default). Setting `IlcLlvmObjectWriter=bitcode` makes it emit them as target-independent LLVM bitcode instead, which is the writer that the native LLVM targets always use (on those targets `bitcode`, or `native` for console targets, is required and `wasm` is rejected). On WebAssembly this is a debugging aid, not a supported configuration for applications: it makes the compiler's data inspectable as LLVM IR, and none of the WebAssembly test runs set it, so use the default `wasm` writer.
