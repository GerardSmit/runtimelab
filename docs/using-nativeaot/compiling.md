# Compiling with NativeAOT-LLVM

The compiler runs on Windows x64, Linux x64, Linux arm64 and macOS arm64. This document is about WebAssembly; see [Compiling native apps with LLVM](native-targets.md) for Windows, Linux and macOS apps.

This document explains how to compile and publish your project using NativeAOT-LLVM toolchain. First, please _ensure that [pre-requisites](prerequisites.md) are installed_. If you are starting a new project, you may find the [samples](../../samples) useful.

## Add ILCompiler package reference

To use NativeAOT-LLVM with your project, you need to add a reference to the ILCompiler NuGet packages containing the Native AOT compiler and runtime. The .NET 11 based packages of this fork are published to GitHub Packages; see [Using the NativeAOT-LLVM packages from GitHub Packages](github-packages.md) for the feed URL and how to authenticate. Make sure the `nuget.config` file for your project contains the following package sources under the `<packageSources>` element:
```xml
<add key="nativeaot-llvm" value="https://nuget.pkg.github.com/OWNER/index.json" />
<add key="nuget" value="https://api.nuget.org/v3/index.json" />
```

If your project has no `nuget.config` file, it may be created by running
```bash
> dotnet new nugetconfig
```

from the project's root directory. New package sources must be added after the `<clear />` element if you decide to keep it.

Once you have added the package sources, add references to the ILCompiler packages by adding the following elements to the project file:
```xml
<ItemGroup>
  <PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM" Version="11.0.*-*" />
  <PackageReference Include="runtime.$(NETCoreSdkPortableRuntimeIdentifier).Microsoft.DotNet.ILCompiler.LLVM" Version="11.0.*-*" />
</ItemGroup>
```

Note that it is important to use _the same version_ for both packages to avoid potential hard-to-debug issues.

## Adjust the project configuration

Set up the project as follows for WebAssembly. `PublishAot` needs the extra `KnownILCompilerPack` item: the SDK has no compiler for the WebAssembly runtime identifiers and otherwise stops with `NETSDK1203: Ahead-of-time compilation is not supported for the target runtime identifier 'browser-wasm'`, before it restores any package. The item tells it to use the packages from the previous step instead (set `IlcLlvmPackageVersion` to the exact version of those packages):
```xml
<PropertyGroup>
  <IlcLlvmPackageVersion>11.0.1-dev</IlcLlvmPackageVersion>
  <PublishAot>true</PublishAot>
  <NativeCodeGen>llvm</NativeCodeGen>
  <MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>
</PropertyGroup>

<ItemGroup>
  <KnownILCompilerPack Remove="Microsoft.DotNet.ILCompiler" />
  <KnownILCompilerPack Include="Microsoft.DotNet.ILCompiler.LLVM"
                       TargetFramework="net11.0"
                       ILCompilerPackNamePattern="runtime.**RID**.Microsoft.DotNet.ILCompiler.LLVM"
                       ILCompilerRuntimePackNamePattern="runtime.**RID**.Microsoft.DotNet.ILCompiler.LLVM"
                       ILCompilerPackVersion="$(IlcLlvmPackageVersion)"
                       ILCompilerPortableRuntimeIdentifiers="win-x64;win-arm64;linux-x64;linux-arm64;osx-x64;osx-arm64;browser-wasm;wasi-wasm"
                       ILCompilerRuntimeIdentifiers="win-x64;win-arm64;linux-x64;linux-arm64;osx-x64;osx-arm64;browser-wasm;wasi-wasm" />
</ItemGroup>
```
The runtime identifiers of the machine that compiles (`win-x64`, `linux-arm64`, and so on) must be in both lists. See the [smoke test project](../../eng/pipelines/runtimelab/smoke-test-publishaot/PublishAotSmokeTest.csproj).

Without `PublishAot`, the packages compile the application when it is published for a WebAssembly runtime identifier. In that case leave the item out and add
```xml
<PropertyGroup>
  <PublishTrimmed>true</PublishTrimmed>
  <SelfContained>true</SelfContained>
  <MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>
</PropertyGroup>
```

Only `dotnet publish` uses NativeAOT. In projects of the SDK's WebAssembly workloads (Blazor WebAssembly and others), build and run keep using the SDK's Mono runtime, and its runtime pack is still restored.

For native targets such as `win-x64`, `PublishAot` together with `<NativeCodeGen>llvm</NativeCodeGen>` selects the LLVM compiler. See [Compiling native apps with LLVM](native-targets.md) for the supported runtime identifiers, what to install and an example.

Note that the wasm-tools workload is identified as a dependency even though its not used, and this confuses the toolchain, hence `MSBuildEnableWorkloadResolver=false`.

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
  - `p1`: a core module for WASI preview 1 (`wasm32-wasip1`), for hosts that only run preview 1, such as Node.js (`node:wasi`), WAMR, Wasmer and older Wasmtime. It links the preview 1 C library of the WASI SDK with `wasm-ld`; the runtime, the native libraries and the framework are the same as for `p2`. Preview 1 has no sockets, no name resolution and no `wasi:http`, so networking fails with `SocketException` (operation not supported), and an app that uses `HttpClient` imports `wasi:http`, which a preview 1 host can't provide. The timers and the async `Main` work as on `p2`: `libWasiPreview1.a` of the package implements the preview 2 clock and poll functions that they use on preview 1. Threaded builds (`WasmEnableThreads`) are always `p1`, since wasi-threads is only defined for preview 1, and any other value is an error.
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

When none of these has the SDK, the publish downloads it from the [releases of the WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases), checks its SHA-256 against the one in the package, and keeps it in `.dotnet/wasi-sdk` of the user profile, for all projects. This happens on Windows (x64), Linux (x64 and arm64) and macOS, and only for versions 33 and 35. The archive has 650 MB on Windows and 190 MB on Linux and macOS, and the extracted SDK needs about 1.6 GB of disk space. The cache folder can be deleted at any time: the next publish downloads again. Restore and design-time builds download nothing.

- `IlcWasiSdkDownload=false` turns the download off, for builds without network access. Install the SDK then as above; one that was downloaded before is still used.
- `IlcWasiSdkCacheDirectory` puts the cache somewhere else.

## WASI host services

The package `Microsoft.DotNet.ILCompiler.LLVM.Wasi`, in the version of the compiler package, gives an application access to services of its WASI host:

```xml
<PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM.Wasi" Version="..." />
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
