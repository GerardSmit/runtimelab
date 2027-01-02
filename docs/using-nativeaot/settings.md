# All settings

The settings are MSBuild properties. Set them in the project file, in `Directory.Build.props`, or on the command line with `-p:Name=value`:

```xml
<PropertyGroup>
  <OptimizationPreference>Speed</OptimizationPreference>
</PropertyGroup>
```

This page has the settings of the LLVM compiler and the ones of .NET that matter most with it. The [settings of Native AOT](https://learn.microsoft.com/dotnet/core/deploying/native-aot/) and the [feature switches for trimming](https://learn.microsoft.com/dotnet/core/deploying/trimming/trimming-options) work too. "Release" means a build with `Optimize=true`, the default of `dotnet publish`.

- [Choosing the compiler](#choosing-the-compiler)
- [Speed and size](#speed-and-size)
- [Features that can be left out](#features-that-can-be-left-out)
- [Debugging](#debugging)
- [WebAssembly](#webassembly)
- [WASI](#wasi)
- [Browser and Node.js](#browser-and-nodejs)
- [Cloudflare Workers](#cloudflare-workers)
- [Native apps](#native-apps)
- [Consoles](#consoles)
- [Garbage collector and threads](#garbage-collector-and-threads)
- [Interop and linking](#interop-and-linking)
- [Diagnostics of the compiler](#diagnostics-of-the-compiler)
- [Old names](#old-names)

## Choosing the compiler

| Property | Default | Meaning |
| --- | --- | --- |
| `PublishAot` | `false`; `true` with the `GerardSmit.NativeAOT.LLVM` SDKs | Compiles the app ahead of time when it is published. |
| `NativeCodeGen` | `llvm` for WebAssembly; with the `GerardSmit.NativeAOT.LLVM` SDKs, for all targets of the packages | `llvm` selects this compiler. `ryujit` selects the NativeAOT compiler of .NET, which has no WebAssembly or consoles. See [Choosing the compiler](compiling.md#choosing-the-compiler). |
| `NativeLib` | `Shared` with `OutputType=Library` | `Shared` for a shared library, `Static` for a static one. |

## Speed and size

| Property | Default | Meaning |
| --- | --- | --- |
| `OptimizationPreference` | none | `Speed` inlines more and uses profiles. `Size` makes smaller, slower code. Without it, the compiler balances the two. |
| `IlcFoldIdenticalMethodBodies` | `false`; `true` with `StackTraceSupport=false` | `true` keeps one copy of methods with the same code. Stack traces can then show the name of the other method. |
| `IlcTrimMetadata` | `true` | `false` keeps the reflection data of everything that is compiled. |
| `IlcInstructionSet` | `simd128` for WebAssembly, else the baseline of the target | The instruction sets that the compiler may use, such as `native` or `x86-64-v3`. The app then needs a CPU that has them. Of the consoles, only [Windows CE](consoles.md#windows-ce) has one: `vfp2`. |
| `IlcMaxVectorTBitWidth` | depends on the target | The largest size of `Vector<T>`, in bits. |
| `IlcLlvmLto` | `thin` for release builds on `win-x64`, else off | Link-time optimization: `thin` or `full`. On WebAssembly it makes the module 4 to 5% larger. |
| `UseSizeOptimizedLinq` | `true` | `false` uses the faster and larger version of LINQ. |
| `IlcMaxLlvmModuleCount` | chosen by the compiler | The largest number of parts that the code is compiled in. |

[Optimizing applications](optimizing.md) and [Reducing the download size of browser apps](browser-size.md) explain what to choose.

## Features that can be left out

Each of these makes the app smaller, mostly on WebAssembly. [Reducing the download size](browser-size.md#opt-outs) has numbers.

| Property | Default | Meaning |
| --- | --- | --- |
| `InvariantGlobalization` | `false` | `true` leaves out the culture data. |
| `InvariantTimezone` | `false` | `true` leaves out the time zones, except UTC. |
| `StackTraceSupport` | `true` | `false` leaves the method names out of stack traces. |
| `StackTraceLineNumberSupport` | `false` | `true` adds file names and line numbers to stack traces. This one makes the app larger. |
| `UseSystemResourceKeys` | `false` | `true` replaces the exception messages of the framework by their keys. |
| `EventSourceSupport` | `false` | `true` keeps `EventSource`. |
| `DebuggerSupport` | none | `true` keeps the helpers for managed debuggers. `false` also leaves out the data with which a debugger can inspect the runtime of a native app. |
| `MetricsSupport` | `true` | `false` turns off the metrics of the libraries. |
| `HttpActivityPropagationSupport` | `true` | `false` leaves out the tracing headers of `HttpClient`. |
| `TrimUnusedJsonConverters` | `true` | `false` keeps all built-in converters of reflection-based JSON. |
| `IlcOmitCompositeTypeHashCodes` | `true` | WebAssembly. `false` stores the hash codes of generic types and arrays instead of computing them. |
| `BlazorWebAssemblyDiagnosticsEnabled` | `false` | Blazor. `true` turns on the events, metrics and tracing that the Blazor SDK enables. |

Item: `IlcResourceKeys` lists assemblies whose `.resx` messages are left out, see [resource keys](browser-size.md#resource-keys-of-classes-generated-from-resx-files). `IlcResourceKeysFrameworkDefaults=false` removes the ones of the framework from the list.

## Debugging

| Property | Default | Meaning |
| --- | --- | --- |
| `NativeDebugSymbols` | WebAssembly: `false` in release builds. Native: `true`, unless `DebugType` is `none` | Writes native debug information: a PDB on Windows, else DWARF. |
| `StripSymbols` | `true`, except on Windows | Puts the debug information of native apps in a file of its own. |
| `WasmEmitSourceMap` | the value of `NativeDebugSymbols` | Browser, with `DotNetJsApi`. Writes the source maps of the JavaScript files. |
| `WasmEmitSymbolMap` | `false` | Browser, with `DotNetJsApi`. Writes a file with the names of the WebAssembly functions. |
| `WasmKeepFunctionNames` | `false` | Browser. Keeps the function names in the module, for the profiler. |
| `EmccEnableAssertions` | `false` | Browser. Turns on the run time checks of Emscripten. |

## WebAssembly

For `browser-wasm` and `wasi-wasm`. [WebAssembly application configuration](compiling.md#webassembly-application-configuration) has the details.

| Property | Default | Meaning |
| --- | --- | --- |
| `WasmEnableThreads` | `false` | Managed threads. On WASI this uses preview 1, or [cooperative threads](wasi-threads.md#cooperative-threads-on-preview-3) with `WasiVersion=p3`. |
| `WasmEnableSIMD` | `true` | WebAssembly SIMD. `false` is for engines without it. |
| `WasmEnableExceptionHandling` | `true` for the browser and WASI preview 3, else `false` | Uses the exceptions of WebAssembly instead of a fallback. |
| `WasmEnableLegacyExceptionHandling` | `false` | `true` uses the older exception instructions, for older engines. |
| `WasmClangOptimization` | `-O2`; `-Oz` with `OptimizationPreference=Size` | The optimization level of clang. |
| `WasmInlineThreshold` | `150`; the value of LLVM with `OptimizationPreference` or `WasmClangOptimization` | How large a method can be that LLVM still inlines. |
| `EmccStackSize` | `1048576` (1 MB) | The size of the native stack, in bytes. Applies to WASI too. |
| `WasmGCSegmentLayout` | `small`; `large` on Cloudflare Workers | `large` gives new objects more room, with fewer but longer collections. |
| `WasmGCMarkSweep` | `false` | Experimental: a mark-and-sweep collector, for apps without threads. It can be many times faster for an app that allocates a lot and keeps much of it alive, and uses more memory. |
| `WasmEnableBulkMemory`, `WasmEnableSignExtension`, `WasmEnableMutableGlobals`, `WasmEnableMultivalue`, `WasmEnableReferenceTypes`, `WasmEnableNonTrappingFloatToIntConversions` | `true` | Features of WebAssembly that all supported engines have. |

## WASI

For `wasi-wasm`.

| Property | Default | Meaning |
| --- | --- | --- |
| `WasiVersion` | `p2`; `p1` with threads | The [version of WASI](compiling.md#webassembly-application-configuration): `p1`, `p2` or `p3` (experimental). |
| `WasiMaximumMemory` | `2147483648` (2 GB) | The most memory that the app can use, in bytes. |
| `WasmProcessorCount` | `4` with threads, else 1 | What `Environment.ProcessorCount` returns, since WASI can't tell. |
| `WasiAspNetCoreServer` | `false`; `true` with the `GerardSmit.NativeAOT.LLVM.Web` SDK | Makes a component for `wasmtime serve`, see [ASP.NET Core on WASI](aspnetcore-server.md#wasi-hosts). |
| `IlcWasiSdkVersion` | 33 for `p1` and `p2`, 35 for `p3` | The [WASI SDK](compiling.md#choosing-the-wasi-sdk) to link with: `33` or `35`. |
| `IlcWasiSdkPath` | the one in `WASI_SDK_PATH` or `WASI_SDK_PATH_<version>` | The folder of an installed WASI SDK. |
| `IlcWasiSdkDownload` | `true` | `false` never downloads a WASI SDK, or restores its package. |
| `IlcWasiSdkCacheDirectory` | `.dotnet/wasi-sdk` in the user profile | Where downloaded WASI SDKs are kept, for projects that reference the packages themselves. With the MSBuild SDK, they are in the NuGet cache. |

Items:

- `WasmWitBindings`: WIT files to [generate C# bindings](interop.md#wit-bindings-on-wasi) from, with the metadata `World`, `Features`, `Public` and `Namespace`.
- `WasmComponentTypeWit`: WIT files that describe imports and exports which the app declares itself.

## Browser and Node.js

For `browser-wasm`.

| Property | Default | Meaning |
| --- | --- | --- |
| `DotNetJsApi` | `true` for projects of the WebAssembly SDK (Blazor) and for apps of the `GerardSmit.NativeAOT.LLVM.Web` SDK, else `false` | Starts the app through `dotnet.js`, for `[JSImport]` and `[JSExport]`. |
| `DotNetJsAspNetCoreServer` | `true` with the package for ASP.NET Core | `false` leaves out `dotnet.aspnetcore.js`. |
| `WasmEnableJspi` | `false` | `true` lets blocking waits in `Main` return to the event loop. It needs a browser with JavaScript Promise Integration. |
| `WasmPThreadPoolInitialSize` | room for the thread pool | With threads: the number of web workers that are loaded before `Main` runs. |
| `WasmOptimizeModule` | `true` in release builds without debug information | Runs `wasm-opt` over the module. |
| `WasmOptimizeModuleFlags` | `-Oz`; `-O3` with `OptimizationPreference=Speed` | The options of `wasm-opt`. |
| `WasmIncludeFullIcuData` | `false`; `true` on Cloudflare Workers with culture data | One file with the data of all cultures. |
| `WasmIcuDataFileName` | none | The culture data file to use, such as `icudt_EFIGS.dat`. |
| `DotNetJsIcuWrapInWasm` | `true`, except in Blazor and on Cloudflare Workers | Serves the culture data as `.wasm` files, which more servers compress. |
| `WasmRuntimeAssetsLocation` | `_framework` in web projects, else next to the app | The folder of the runtime files. |
| `IlcEmscriptenDownload` | `true` | With the `GerardSmit.NativeAOT.LLVM` SDKs: `false` never restores the packages of [Emscripten](prerequisites.md#emscripten-sdk). For Blazor, `true` restores them outside of `dotnet publish` too. |
| `WasmHtmlTemplate` | the page of Emscripten | The HTML page for an app without `DotNetJsApi`. |
| `EmccInitialHeapSize`, `EmccMaximumHeapSize` | chosen by Emscripten | The memory at the start and at most, in bytes. |
| `EmccEnvironment` | all | With `DotNetJsApi`: where the JavaScript runs, such as `web,worker` or `node`. |
| `EmccFlags`, `EmccExtraArgs` | none | More options for the link with Emscripten. |
| `EmccExtraLDFlags` | none | The same, only with `DotNetJsApi`. |

Item: `WasmImportSymbol` names functions that native code imports and JavaScript supplies, see [module imports](compiling.md#webassembly-module-imports).

## Cloudflare Workers

See [Running on Cloudflare Workers](workers.md).

| Property | Default | Meaning |
| --- | --- | --- |
| `WasmCloudflareWorkers` | `false` | `true` makes a Worker. It also sets smaller defaults for other settings on this page. |
| `WasmWorkersEntry` | `workers-entry.mjs` | The entry module. |
| `WasmWorkersName` | from the name of the assembly | The name of the Worker. |
| `WasmWorkersCompatibilityDate` | `2026-12-01` | The compatibility date of the Worker. |
| `WasmWorkersGenerateConfig` | `true` | `false` doesn't write `wrangler.jsonc` and `workerd.capnp`. |

`WasmCloudflareWorkers` sets `InvariantGlobalization`, `InvariantTimezone` and `UseSystemResourceKeys` to `true`, `DebuggerSupport`, `MetricsSupport`, `HttpActivityPropagationSupport`, `NullabilityInfoContextSupport` and `XmlResolverIsNetworkingEnabledByDefault` to `false`, `WasmGCSegmentLayout` to `large`, and `WasmOptimizeModule` to `true` unless there is native debug information. A value in the project wins.

## Native apps

For `win-*`, `linux-*` and `osx-*` with `NativeCodeGen=llvm`. See [Compiling native apps with LLVM](native-targets.md).

| Property | Default | Meaning |
| --- | --- | --- |
| `IlcLlvmClang` | the one that the MSBuild SDK gets; without it, [an installed one](native-targets.md#clang) | The path of the clang that compiles the code. |
| `IlcLlvmClangDownload` | `true` | MSBuild SDK: `false` gets no clang, and uses an installed one. |
| `IlcLlvmLldLink` | the one next to `IlcLlvmClang` | Windows: the linker for link-time optimization. |
| `IlcLlvmClangOptimization` | `-O2`; `-Oz` with `OptimizationPreference=Size`; `-O0` in debug builds | The optimization level of clang. |
| `IlcLlvmExceptionHandlingModel` | `native` for `win-x64`, `linux-x64` and `osx-arm64`, else `emulated` | `native` uses the exceptions of the system. `emulated` works everywhere. |
| `LinkerFlavor` | `bfd` on Linux, `lld` with link-time optimization | Linux: the linker. |
| `IlcDehydrate` | `true`; on Windows only with `OptimizationPreference=Size` | Stores the data of the runtime compressed. |
| `ControlFlowGuard` | none | Windows: `Guard` turns on Control Flow Guard. |

## Consoles

The title, the icon, the sizes of the memory and the C files of an app for a console: see [the settings for consoles](consoles.md#settings) and [making a game](consoles.md#making-a-game).

## Garbage collector and threads

| Property | Default | Meaning |
| --- | --- | --- |
| `ConcurrentGarbageCollection` | `true` | `false` turns off the background collections. |
| `ServerGarbageCollection` | `false` | Native only: `true` uses the server GC. |
| `ThreadPoolMinThreads`, `ThreadPoolMaxThreads` | chosen at run time | The limits of the thread pool. |

## Interop and linking

See [Managed/Native Interop in AOT](interop.md). These are items, except for the last one.

| Item | Meaning |
| --- | --- |
| `DirectPInvoke` | A native library that is bound when the app is linked. WebAssembly needs it for each native library. |
| `DirectPInvokeList` | A file with such libraries and functions. |
| `NativeLibrary` | A static library to link. |
| `LinkerArg` | An option for the linker. |
| `UnmanagedEntryPointsAssembly` | Another assembly whose `[UnmanagedCallersOnly]` methods are exported. |
| `RdXmlFile` | An [rd.xml](rd-xml-format.md) file with what reflection needs. |
| `IlcArg` | An option for the compiler itself. |
| `IlcExportUnmanagedEntrypoints` (property) | `true` exports the `[UnmanagedCallersOnly]` methods of an executable. Libraries do it by default. |

## Diagnostics of the compiler

The files are written to the `native` folder below `obj`.

| Property | Meaning |
| --- | --- |
| `IlcGenerateMstatFile` | `true` writes the size of each method and type, for tools such as Sizoscope. |
| `IlcGenerateMapFile` | `true` writes a map of the output. |
| `IlcGenerateDgmlFile` | `true` writes why each method and type is in the app. |
| `IlcGenerateMetadataLog` | `true` writes a list of the reflection data. |
| `IlcVerboseLogging` | `true` shows what the compiler does. |
| `IlcSingleThreaded` | `true` compiles on one thread. |
| `IlcLlvmObjectWriter` | WebAssembly: `bitcode` writes the data of the compiler as LLVM bitcode, to look at. |

## Old names

`IlcOptimizationPreference` still works, with the warning `NAOTLLVM001`. Use `OptimizationPreference`. The same warning tells when a project uses `IlcInvariantGlobalization`, `IlcGenerateStackTraceData` or `IlcDisableReflection`, which have no effect. See [Options related to code generation](optimizing.md#options-related-to-code-generation).
