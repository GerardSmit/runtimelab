## About

Services of the WASI host for applications compiled by NativeAOT-LLVM to `wasi-wasm`. Use the version of the `Microsoft.DotNet.ILCompiler.LLVM` package.

## Key features

- `AddWasiConfig()` adds the values that the host passes through `wasi:config/store` to `IConfiguration`.
- `WasiKeyValueCache` is an `IDistributedCache` over `wasi:keyvalue/store`.
- `WasiAsync` connects the async functions of the component model to tasks, for imports and exports of an application for WASI preview 3 (`WasiVersion=p3`).
- A source generator writes C# bindings for WIT files (`WasmWitBindings` items, with `WasmWitGenerator=true`).

A component imports only the interfaces that the application calls. The interfaces are experimental and need WASI preview 2, or preview 3 for `WasiAsync`. On other platforms the calls throw `PlatformNotSupportedException`.

## How to use

```csharp
IConfiguration configuration = new ConfigurationBuilder().AddWasiConfig().Build();

services.AddSingleton<IDistributedCache>(new WasiKeyValueCache());
```

In Wasmtime, `-S config -S config-var=Key=Value` passes a value, and `-S keyvalue` offers the store. `wasi:keyvalue` cannot expire values, so the cache rejects entry options with an expiration.

## Feedback

Report problems in the repository of this package.
