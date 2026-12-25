# Reducing the download size of browser apps

A browser app compiled with Native AOT for WebAssembly downloads `dotnet.native.wasm`, which holds the runtime, the framework code the app uses and the app itself, plus the JavaScript files that load it. The wasm file is the largest part. Servers normally send it compressed, so compare sizes after brotli compression rather than the raw file size.

The options below are MSBuild properties. Set them in the project file:

```xml
  <PropertyGroup>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
```

See [Optimizing programs targeting Native AOT](optimizing.md) for the general options. This page lists the ones that matter most for browser apps, what each one removes and what the app loses.

## Measured effect

The table shows the download in KiB, raw / brotli, with the change in brotli size from the baseline in brackets. Each row changes one thing from the baseline, except where noted. The numbers come from issue #193.

- **worker**: a request handler using the JavaScript API, with `HttpClient` and source-generated JSON.
- **blazor**: the Blazor WebAssembly template.

| Change | worker | blazor |
| --- | --- | --- |
| baseline | 7352 / 1793 | 14353 / 3004 |
| `InvariantGlobalization=true` | 3917 / 920 (-49%) | 10953 / 2147 (-29%) |
| `StackTraceSupport=false` | 7032 / 1687 (-6%) | 13754 / 2816 (-6%) |
| feature switches (see below) | 7121 / 1745 (-3%) | 13001 / 2750 (-8%) |
| `InvariantTimezone=true` | 6864 / 1714 (-4%) | 13904 / 2930 (-2%) |
| `OptimizationPreference=Size` | 7141 / 1759 (-2%) | 13861 / 2926 (-3%) |
| `NativeDebugSymbols=false` | 7004 / 1780 (-1%) | 13549 / 2984 (-1%) |
| `WasmCloudflareWorkers=true` | 3201 / 793 (-56%) | n/a |
| all of the above plus wasm-opt | 2324 / 672 (-63%) | 6279 / 1591 (-47%) |
| same app on the .NET SDK's own WebAssembly runtime | 6501 / 2013 | 8503 / 2652 |

The savings overlap, so they do not add up.

## Opt-outs

### Invariant globalization

```xml
<InvariantGlobalization>true</InvariantGlobalization>
```

Removes ICU and its data, which is the largest single saving. The app loses culture-specific behavior: formatting, parsing, comparison and casing of text use the invariant culture, and other cultures are not available.

### Invariant time zones

```xml
<InvariantTimezone>true</InvariantTimezone>
```

Removes the time zone data. `TimeZoneInfo` only knows UTC, so conversion to local or named time zones does not work.

### Stack trace support

```xml
<StackTraceSupport>false</StackTraceSupport>
```

Removes the data that maps code addresses to method names. Exception stack traces no longer contain method names.

### Feature switches

```xml
<UseSystemResourceKeys>true</UseSystemResourceKeys>
<EventSourceSupport>false</EventSourceSupport>
<DebuggerSupport>false</DebuggerSupport>
<MetricsSupport>false</MetricsSupport>
<HttpActivityPropagationSupport>false</HttpActivityPropagationSupport>
<NullabilityInfoContextSupport>false</NullabilityInfoContextSupport>
<XmlResolverIsNetworkingEnabledByDefault>false</XmlResolverIsNetworkingEnabledByDefault>
```

| Property | What it removes | What the app loses |
| --- | --- | --- |
| `UseSystemResourceKeys=true` | framework resource strings, including the classes generated from `.resx` files in framework assemblies (such as Blazor's routing messages, see below) | exception messages from the framework become resource keys |
| `EventSourceSupport=false` | EventSource and its event providers | runtime and library tracing |
| `DebuggerSupport=false` | debugger attributes and display helpers | debugger display text for framework types |
| `MetricsSupport=false` | `System.Diagnostics.Metrics` support in the libraries | built-in metrics |
| `HttpActivityPropagationSupport=false` | distributed tracing headers in `HttpClient` | `traceparent` headers on outgoing requests |
| `NullabilityInfoContextSupport=false` | `NullabilityInfoContext` | reflection-based nullability queries |
| `XmlResolverIsNetworkingEnabledByDefault=false` | network access in the default XML resolver | XML documents that load external resources over the network |

Blazor: the Blazor WebAssembly SDK of .NET 11 turns on `EventSourceSupport`, `MetricsSupport` and `HttpActivityPropagationSupport` for diagnostics through EventPipe. This runtime has no EventPipe on the browser, so nothing outside the app can read those events, and the build turns the diagnostics off (`BlazorWebAssemblyDiagnosticsEnabled=false`) unless the project sets the property itself. Set it to `true` to turn them on again. For the Blazor template, that makes the module 8.6% smaller raw (10,964,092 to 10,016,185 bytes) and 7.3% smaller with brotli (2,561,546 to 2,375,004 bytes). The first render in headless Chrome, 15 loads each on a busy machine, took a median of 348 ms instead of 365 ms and at least 294 ms instead of 320 ms.

#### Resource keys of classes generated from .resx files

`UseSystemResourceKeys` turns the framework's own resource classes (`SR`) into resource keys. Libraries also have classes generated from `.resx` files, with a static `GetResourceString` method and a `ResourceManager` property. Blazor's routing messages are one example. Each such class keeps `ResourceManager`, its readers and the resources in the app. The `IlcResourceKeys` items list the assemblies whose generated classes return resource keys instead:

```xml
<ItemGroup>
  <!-- Every generated class of the assemblies the pattern matches; "aspnet" only names the entry. -->
  <IlcResourceKeys Include="aspnet" Assembly="Microsoft.AspNetCore.*" />
  <!-- One class of one assembly, and only these keys ("*" at the end matches a prefix). -->
  <IlcResourceKeys Include="MyApp" Type="MyApp.Resources.Errors" Keys="NotFound;Invalid*" />
</ItemGroup>
```

- Without `Assembly`, the item is the assembly name. With `Assembly`, the item only names the entry (so that it can be removed), and `Assembly` is the assembly name, where `*` matches any text.
- `Type` (optional) is the full name of one class.
- `Keys` (optional) is a `;`-separated list of keys, where a `*` at the end matches a prefix. Other keys keep their messages, so the class still needs `ResourceManager` and the app doesn't get smaller.

With `UseSystemResourceKeys=true`, the build lists the framework's assemblies by default: the entries `System`, `Microsoft.Extensions` and `Microsoft.AspNetCore`, for `System.*`, `Microsoft.Extensions.*` and `Microsoft.AspNetCore.*`. A project can remove one of them (`<IlcResourceKeys Remove="Microsoft.AspNetCore" />`), or all of them with `<IlcResourceKeysFrameworkDefaults>false</IlcResourceKeysFrameworkDefaults>`. Items the project adds itself apply even without `UseSystemResourceKeys`. The classes of the app keep their messages unless the project lists them, since they may hold the text of its UI.

For the Blazor template, the default list saves 11.5 KB of the brotli download (0.8%). A route template error then has the resource key as its message, for example `TemplateRoute_InvalidLiteral`.

### Optimize for size

```xml
<OptimizationPreference>Size</OptimizationPreference>
```

The compiler favors smaller code over faster code, for example by inlining less. The app can run slower.

### Optimization level of the compiled code

```xml
<WasmClangOptimization>-O3</WasmClangOptimization>
```

Release builds compile the methods with clang at `-O2`, like WASI. `-O3` gives a module that is 1 to 2% larger and no faster. `WasmClangOptimization` picks another level (`-O1`, `-O3`, ...); without it, `OptimizationPreference=Size` selects `-Oz`. On its own, `-Os` or `-Oz` gives almost the same code as `-O2`, because the compiler marks the methods that LLVM should optimize for size only with `OptimizationPreference=Size`. So use that option instead of another level.

A console app with n-body, source-generated JSON and a dictionary and strings loop, in Node (minimum of 5 rounds of 9 runs, ms per iteration, the machine under other load):

| Level | Raw | gzip | brotli | n-body | JSON | dictionary | start of the runtime |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `-O3` | 3,791,766 | 1,445,810 | 1,131,012 | 20.3 | 32.2 | 25.5 | 131 ms |
| `-O2` | 3,749,628 (-1.1%) | 1,434,468 | 1,124,564 (-0.6%) | 20.0 | 31.6 | 25.0 | 110 ms |
| `-Os` | 3,749,628 | 1,434,468 | 1,125,248 | 20.7 | 30.0 | 26.6 | 132 ms |
| `-Oz` | 3,748,667 | 1,433,651 | 1,124,393 | 20.1 | 29.5 | 25.3 | 113 ms |

The differences between the rows of the time columns are within the noise of the machine. In headless Chrome, the first load of the same app until `Main` returned took at least 134 ms with `-O3` and 84 ms with `-O2` (18 loads each, most of them slower because of other builds). The Package smoke test of issue #343 gave 3,483,986 bytes at `-O3` and 3,426,564 at `-O2` (-1.6%), the Blazor template 12,433,197 and 12,283,629 (-1.2%).

### Inlining by LLVM

```xml
<WasmInlineThreshold>225</WasmInlineThreshold>
```

The JIT has already inlined the methods it found useful when LLVM gets the code, and LLVM then inlines more. The threshold limits the cost of a method that LLVM still inlines. A release build uses 150 by default, on WASI too. With `OptimizationPreference=Size`, the threshold of `-Oz` applies (5), which the property doesn't change. With `OptimizationPreference=Speed` or `WasmClangOptimization`, LLVM's own value applies (225), unless the project sets the property.

The microbenchmarks on WASI, with the average time of 53 benchmarks compared with 225 (the noise is about 1.5%):

| Threshold | Raw | gzip | Time |
| --- | --- | --- | --- |
| 225 | 1,474,409 | 530,414 | 1 |
| 150 | 1,439,860 (-2.3%) | 519,852 (-2.0%) | 0.97 |
| 100 | 1,431,087 (-2.9%) | 516,774 (-2.6%) | 1.02 |
| 75 | 1,424,386 (-3.4%) | 514,069 (-3.1%) | 0.99 |

The same programs built for the browser go from 1,236,729 to 1,216,214 bytes with 150 (-1.7%, gzip -1.3%).

### WebAssembly SIMD

```xml
<WasmEnableSIMD>false</WasmEnableSIMD>
```

Browser and WASI builds use WebAssembly SIMD by default. It adds 35-41 KB to `dotnet.native.wasm` (0.6-1.4% of the brotli download). In return, span and vector paths run 2 to 10 times faster (`Span.IndexOf` on 16 MiB: 1.7 ms against 17.8 ms), and a Workers request that searches and compares 1 MiB buffers uses 5-6 ms of CPU instead of 44-47 ms. Set the property to `false` only for a runtime without SIMD or when every byte counts and the app does not process much data.

### Native debug symbols

```xml
<NativeDebugSymbols>false</NativeDebugSymbols>
```

Leaves the debug information out of `dotnet.native.wasm`. The saving is small, but native debugging of the app is no longer possible.

### Optimize the module with wasm-opt

```xml
<WasmOptimizeModule>true</WasmOptimizeModule>
```

Runs `wasm-opt -Oz` over the linked `dotnet.native.wasm` (set `WasmOptimizeModuleFlags` for other passes). It inlines and merges small functions, so the browser compiles fewer functions at startup and the module is smaller. The native debug information no longer matches the module.

No data has an address below 1024, so the build also passes `--low-memory-unused`: wasm-opt then moves small offsets into the loads and stores.

The stack trace data identifies methods by their function index, which wasm-opt changes, so the build rewrites those indices after wasm-opt. To keep their frames in stack traces, methods with stack trace data are not inlined, and wasm-opt does not merge similar or identical functions. With `IlcFoldIdenticalMethodBodies=true`, it folds methods with identical code into one, like the compiler does on other targets: the frames of such a method then show the name of the method it was folded with. With `StackTraceSupport=false`, wasm-opt is free to inline and merge everything, which gives the biggest saving.

The module has no function names, so the browser's own stacks and profiles show `wasm-function[N]`. Set `WasmKeepFunctionNames=true` to keep the names, also after wasm-opt. This makes the download bigger.

The Blazor template with the other options of this page, on a first visit (median of 44 runs):

| Stack traces | wasm-opt | Size | Functions compiled at startup | First render |
| --- | --- | --- | --- | --- |
| yes | no | 7973 KB | 3534 | 290 ms |
| yes | yes | 7600 KB | 3232 | 283 ms |
| yes, `IlcFoldIdenticalMethodBodies=true` | yes | 6935 KB | 2881 | 263 ms |
| no | no | 7479 KB | 3533 | 252 ms |
| no | yes | 6067 KB | 2189 | 233 ms |

The first three rows and the last two were measured in separate sessions, so compare times within each group.

### Hash codes of composite types

On by default; to opt out:

```xml
<IlcOmitCompositeTypeHashCodes>false</IlcOmitCompositeTypeHashCodes>
```

Every type structure (MethodTable) carries a hash code of the type's name, which the runtime uses to look types up. These hash codes are random numbers, so compression can't shrink them. For generic instantiations, arrays, pointers and byrefs, the compiler leaves the hash code out, and the runtime computes it from the hash codes of the components when it is needed. For the Blazor template with the options of this page, this saves 50 KB of the brotli download (3.3%).

### Native stack overflow checks

On by default; to opt out:

```xml
<ItemGroup>
  <IlcArg Include="--codegenopt:JitNativeFrameCheckThreshold=FFFFFFFF" />
</ItemGroup>
```

Methods that make calls and keep data on the native stack check, at their start, that the native stack has not run out. With the check, deep recursion fails with a stack overflow instead of overwriting the memory below the stack (on WASI, the static data). The check costs about 3.5 bytes per method that has it: 11 KB (0.12%) of the code of the Blazor template. The value is the frame size in bytes, in hexadecimal, up to which methods are not checked. `FFFFFFFF` turns the check off. Only turn it off for code that cannot recurse deeply.

## Cloudflare Workers

```xml
<WasmCloudflareWorkers>true</WasmCloudflareWorkers>
```

Targets Cloudflare Workers. It turns on invariant globalization, invariant time zones, the feature switches above and [wasm-opt](#optimize-the-module-with-wasm-opt) by default, so an app gets the savings without setting each property. An explicit value in the project file still wins (wasm-opt stays off when `NativeDebugSymbols=true`). A Worker compiles its module when it loads, so a smaller module also starts faster. It also sets `WasmGCSegmentLayout` to [`large`](#gc-segment-layout).

Cloudflare limits the gzip-compressed size of a Worker. wasm-opt makes the module of a Worker smaller in every form, with stack traces kept:

| Worker (with the defaults of `WasmCloudflareWorkers`) | wasm-opt | Raw | gzip | brotli |
| --- | --- | --- | --- | --- |
| HTTP benchmark | no | 2658 KB | 951 KB | 698 KB |
| HTTP benchmark | yes | 2472 KB (-7.0%) | 913 KB (-4.0%) | 677 KB (-2.9%) |
| Blazor static SSR (`HtmlRenderer`) | no | 2782 KB | 994 KB | 719 KB |
| Blazor static SSR (`HtmlRenderer`) | yes | 2594 KB (-6.8%) | 960 KB (-3.4%) | 701 KB (-2.5%) |

Start the runtime in the global scope of the Worker's module (a top-level `await startDotnetOnWorkers(...)`, see `dotnet.workers.js`) rather than in its first request. Cloudflare starts new isolates as the load grows, and each one starts the runtime. In the global scope, that work counts towards the Worker's startup time instead of the CPU time of the first request in the isolate. Call the request handler once there too, so that its code is compiled before the first request. Code that runs in the global scope cannot do I/O or wait on timers, and cannot get cryptographically secure random values.

Workers run no code between requests, so .NET timers do not run in the background. A timer that is due after the request that set it has ended (a fire-and-forget `Task.Delay(...).ContinueWith(...)`, a `System.Threading.Timer`, a background loop) runs at the start of the next request, and only if one comes. Work that must run between requests needs `ctx.waitUntil` (for work that ends soon after the response) or a Durable Object alarm.

| Where the runtime starts (benchmark app on Cloudflare, about 500 requests) | Worker startup time | requests over 10 ms CPU | highest request CPU |
| --- | --- | --- | --- |
| first request | 19 ms | 23% | 179 ms |
| global scope | 169 ms | 20% | 70 ms |
| global scope, each route called once there | 61 to 120 ms | 1.6% | 14 ms |

Issue #241 has the measurements.

Only call routes that do no I/O and set no timers in the global scope. Do not call a route that does I/O there and catch the refusal: the refused call is the timer of `HttpClient`'s timeout, and every later request to that route is then cancelled as hung. The first request to an I/O route in each isolate costs about 25 ms of CPU for compiling its code, and later ones about 2 ms. A Worker that keeps ICU (`InvariantGlobalization=false`) does not start yet (#538).

[Cloudflare Workers HTTP benchmark](workers-benchmark.md) has the upload size, latency, CPU time and memory of the size options on Cloudflare and in workerd.

### GC segment layout

```xml
<WasmGCSegmentLayout>large</WasmGCSegmentLayout>
```

The GC of a WebAssembly app keeps small objects in one 4 MiB segment and large and pinned objects in two more 4 MiB segments (`small`, the default). With `large`, the small object segment is 8 MiB, the large and pinned object segments are 2 MiB each, and the gen0 budget is 2 MiB instead of 1 MiB. The segments take the same 12 MiB.

More room for gen0 means fewer GCs, and fewer short-lived objects are promoted to gen1 and gen2. In a Worker that serves 10,000 requests in workerd, it lowers the GCs from 658/229/25 (gen0/gen1/gen2) to 382/70/19, the total GC pause from about 480 ms to about 425 ms, and the peak linear memory from 19.1 MiB to 17.1 MiB. Each GC is longer, though: the longest pause went from about 7 ms to about 10 ms.

It does not suit every app. Apps with a large gen2 can spend longer in the GC. Measure before turning it on outside Workers. Set it to `small` to turn it off on Workers.

## Reflection-based JSON

Prefer source-generated JSON (`JsonSerializerContext`): it keeps only the code for the types the app serializes.

When an app uses the reflection-based serializer (Blazor does), the resolver keeps a built-in converter only for types the app can use, such as a property type, an array element or a generic argument. Converters of other built-in types (for example `Int128` or `Decimal128`) are left out. This saves 400 KiB raw / 48 KiB brotli in the Blazor template. Set `TrimUnusedJsonConverters` to `false` to keep them all.

With the reflection-based serializer, collections of value types (`DateOnly[]`, `List<int>`, `Dictionary<string, Guid>`) fail with "missing native code or metadata": their converters are generic types that would have to be created at run time. NativeAOT on other platforms has the same limitation. Use source generation for those types.

## Startup time

A smaller download also starts faster. On its first visit, the browser compiles each function of `dotnet.native.wasm` the first time it runs, and that compilation is the largest part of the startup. The Blazor template, served from the same machine to Chrome, renders in:

| Change | first visit | repeat visit |
| --- | --- | --- |
| baseline | 447 ms | |
| `InvariantGlobalization=true` | 323 ms | |
| all of the options in the table above | 270 ms | 110 ms |
| same app on the .NET SDK's own WebAssembly runtime | 778 ms | |

On a repeat visit, Chrome takes the compiled code from its cache if the module came from the HTTP cache. Serve the files whose names include a hash, such as `dotnet.native.<hash>.wasm`, with a long cache lifetime. Over a real network, the download adds to these times.

A Cloudflare Worker with the options of `WasmCloudflareWorkers` loads in about 30 ms in workerd, and its first request, which starts the runtime, takes about 25 ms. Issue #211 has the breakdown. Started in the global scope, the start moves out of the first request (see [Cloudflare Workers](#cloudflare-workers)).

## What not to do

- `<IlcArg Include="--reflectiondata:none" />` and `JsonSerializerIsReflectionEnabledByDefault=false` break Blazor, which needs reflection data at run time.
- Do not run wasm-opt by hand over a module that has stack trace data: it changes the function indices that the data refers to, so stack traces stop matching. Use `WasmOptimizeModule` instead.

## Measuring

The scripts in `eng/pipelines/runtimelab/browser-size` build the sample apps with each option and report the raw and brotli sizes. Issue #193 has the full numbers.
