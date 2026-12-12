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
| `UseSystemResourceKeys=true` | framework resource strings | exception messages from the framework become resource keys |
| `EventSourceSupport=false` | EventSource and its event providers | runtime and library tracing |
| `DebuggerSupport=false` | debugger attributes and display helpers | debugger display text for framework types |
| `MetricsSupport=false` | `System.Diagnostics.Metrics` support in the libraries | built-in metrics |
| `HttpActivityPropagationSupport=false` | distributed tracing headers in `HttpClient` | `traceparent` headers on outgoing requests |
| `NullabilityInfoContextSupport=false` | `NullabilityInfoContext` | reflection-based nullability queries |
| `XmlResolverIsNetworkingEnabledByDefault=false` | network access in the default XML resolver | XML documents that load external resources over the network |

Blazor: .NET 11 turns diagnostics on by default. Set `BlazorWebAssemblyDiagnosticsEnabled=false` to turn them off.

### Optimize for size

```xml
<OptimizationPreference>Size</OptimizationPreference>
```

The compiler favors smaller code over faster code, for example by inlining less. The app can run slower.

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

The stack trace data identifies methods by their function index, which wasm-opt changes, so the build rewrites those indices after wasm-opt. To keep their frames in stack traces, methods with stack trace data are not inlined, and wasm-opt does not merge similar or identical functions. With `IlcFoldIdenticalMethodBodies=true`, it folds methods with identical code into one, like the compiler does on other targets: the frames of such a method then show the name of the method it was folded with. With `StackTraceSupport=false`, wasm-opt is free to inline and merge everything, which gives the biggest saving.

The Blazor template with the other options of this page, on a first visit (median of 44 runs):

| Stack traces | wasm-opt | Size | Functions compiled at startup | First render |
| --- | --- | --- | --- | --- |
| yes | no | 7973 KB | 3534 | 290 ms |
| yes | yes | 7600 KB | 3232 | 283 ms |
| yes, `IlcFoldIdenticalMethodBodies=true` | yes | 6935 KB | 2881 | 263 ms |
| no | no | 7479 KB | 3533 | 252 ms |
| no | yes | 6067 KB | 2189 | 233 ms |

The first three rows and the last two were measured in separate sessions, so compare times within each group.

## Cloudflare Workers

```xml
<WasmCloudflareWorkers>true</WasmCloudflareWorkers>
```

Targets Cloudflare Workers. It turns on invariant globalization, invariant time zones and the feature switches above by default, so an app gets the savings without setting each property. An explicit value in the project file still wins. A Worker compiles its module when it loads, so a smaller module also starts faster.

Start the runtime in the global scope of the Worker's module (a top-level `await startDotnetOnWorkers(...)`, see `dotnet.workers.js`) rather than in its first request. Cloudflare starts new isolates as the load grows, and each one starts the runtime. In the global scope, that work counts towards the Worker's startup time instead of the CPU time of the first request in the isolate. Call the request handler once there too, so that its code is compiled before the first request. Code that runs in the global scope cannot do I/O or wait on timers, and cannot get cryptographically secure random values.

| Where the runtime starts (benchmark app on Cloudflare, about 500 requests) | Worker startup time | requests over 10 ms CPU | highest request CPU |
| --- | --- | --- | --- |
| first request | 19 ms | 23% | 179 ms |
| global scope | 169 ms | 20% | 70 ms |
| global scope, each route called once there | 61 to 120 ms | 1.6% | 14 ms |

Issue #241 has the measurements.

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
