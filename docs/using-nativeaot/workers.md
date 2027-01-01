# Running on Cloudflare Workers

An application published with `WasmCloudflareWorkers` runs as a Cloudflare Worker. The runtime is started by JavaScript, and a small module of your own calls into the application on each request. The publish writes the configuration that Wrangler (and workerd, for local runs) needs, so the published folder can be run and deployed as it is.

## The project

```xml
<PropertyGroup>
  <OutputType>Exe</OutputType>
  <ImplicitUsings>enable</ImplicitUsings>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks> <!-- For [JSExport]. -->
  <DotNetJsApi>true</DotNetJsApi>
  <WasmCloudflareWorkers>true</WasmCloudflareWorkers>
</PropertyGroup>
<ItemGroup>
  <Content Include="workers-entry.mjs" CopyToPublishDirectory="PreserveNewest" />
</ItemGroup>
```

`WasmCloudflareWorkers` turns on the size defaults described in [Reducing the download size of browser apps](browser-size.md#cloudflare-workers): invariant globalization and time zones, wasm-opt, and no native debug information. The application must be single-threaded and started through the JS runtime (`DotNetJsApi`).

The methods the Worker calls are `[JSExport]` methods. The application also needs a `Main`, which can be empty:

```csharp
using System.Runtime.InteropServices.JavaScript;

internal static partial class Handler
{
    [JSExport]
    internal static async Task<string> HandleAsync(string url) => $"Hello from {url}";

    private static void Main() { }
}
```

## The entry module

The published folder gets `dotnet.js`, `dotnet.native.js`, `dotnet.runtime.js`, `dotnet.native.wasm` and `dotnet.workers.js`. The entry module is yours: it imports them, starts the runtime with `startDotnetOnWorkers` and wraps each request in `runWithRuntimeJobs`, which keeps the timers of the runtime working while requests run concurrently.

```js
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";

const exports = await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "MyApp" });
const handler = exports.MyApp.Handler;
await handler.HandleAsync("http://localhost/"); // compiles the handler before the first request

export default {
    fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async () => new Response(await handler.HandleAsync(request.url)))
};
```

`wasmModule` is a `WebAssembly.Module` that the platform compiled when the Worker was uploaded: Workers do not compile modules from bytes. Starting the runtime in the global scope (the top-level `await`) puts its start into the startup time of the Worker rather than into the CPU time of the first request, but the global scope cannot do I/O or wait on timers. If `Main` does, start the runtime in the first request instead. `dotnet.workers.js` documents both ways.

## The configuration

The publish writes two files next to the others:

- `wrangler.jsonc`, the configuration of Wrangler, with `no_bundle = true` (Wrangler's own bundling would rewrite the modules of the runtime), an `ESModule` rule for `**/*.js` and `**/*.mjs`, a `CompiledWasm` rule for `**/*.wasm`, and a `Data` rule for `**/*.dat` (the ICU data, see below);
- `workerd.capnp`, the configuration of workerd for a local run: `workerd serve workerd.capnp` listens on `127.0.0.1:8787`.

| Property | Default | Meaning |
| --- | --- | --- |
| `WasmWorkersEntry` | `workers-entry.mjs` | The entry module: the `main` of Wrangler, and a module in `workerd.capnp`. |
| `WasmWorkersName` | the assembly name, lower case, with `.` and `_` as `-` | The name of the Worker. |
| `WasmWorkersCompatibilityDate` | `2026-12-01` | The compatibility date of the Worker. |
| `WasmWorkersGenerateConfig` | `true` | `false` writes neither file. |

An application that has its own `wrangler.jsonc`, `wrangler.json` or `wrangler.toml` in the project folder keeps it: no `wrangler.jsonc` is written (add yours as `Content` with `CopyToPublishDirectory`). The same goes for a `workerd.capnp` in the project folder.

The generated files list only the modules of the runtime and the entry module. A module of your own that the entry imports is found by Wrangler through the `ESModule` rule, but must be added to `workerd.capnp` by hand (or use your own `workerd.capnp`).

## Culture data

`WasmCloudflareWorkers` turns on invariant globalization. An application that formats or compares text for other cultures sets `InvariantGlobalization` to `false`. The publish then adds the ICU data as `icudt.dat`, a file with the data of all cultures: a Worker serves users of every culture, so the loader does not pick a part of the data by the culture of the isolate, as it does in a browser. Wrangler uploads it as a `Data` module (the generated `workerd.capnp` lists it too), and `dotnet.workers.js` gives its bytes to the runtime. Nothing changes in the entry module.

The file adds about 1.6 MB raw to the Worker. For fewer cultures, name a smaller data file of the runtime pack with `WasmIcuDataFileName`, for example `icudt_EFIGS.dat` (English, French, Italian, German and Spanish). The data file cannot be served as a WebAssembly module (`DotNetJsIcuWrapInWasm`) on Workers, because a Worker gets a `.wasm` file only as a compiled module, not as bytes.

## Run and deploy

From the published folder:

```
wrangler dev          # runs the Worker locally in workerd, on http://localhost:8787
wrangler deploy       # uploads it to your Cloudflare account
```

Without Wrangler, `workerd serve workerd.capnp` runs the same files.

## Do not upload `dotnet.native.debug.wasm`

A Worker cannot use the native debug information, and the file is several times larger than the module. With `WasmCloudflareWorkers`, `NativeDebugSymbols` defaults to `false` for an optimized build, so a default publish does not write it. `NativeDebugSymbols=true` writes it again, and turns wasm-opt off, which makes the module larger. If you need the debug information for a local investigation, keep that publish out of the folder you deploy: the `CompiledWasm` rule matches every `.wasm` file, and Wrangler would upload the debug file too.

## Size limits

Cloudflare limits the gzip-compressed size of a Worker: 3 MB on the Free plan and 10 MB on the paid plan. The module of a small application is about 2.7 MB raw (about 1 MB gzip-compressed), and the options of `WasmCloudflareWorkers` are what keeps it there. If the application grows toward the limit, see [Reducing the download size of browser apps](browser-size.md), which lists what each option saves. Check the numbers `wrangler deploy --dry-run` prints (it shows the total and the gzip size) before deploying.
