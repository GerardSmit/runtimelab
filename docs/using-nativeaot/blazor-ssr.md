# Server-side rendering of Blazor components

Razor components can be rendered to HTML on the WebAssembly targets (WASI, Node.js and Cloudflare Workers) with `HtmlRenderer`, without a web server. The full ASP.NET Core server (Kestrel, `MapRazorComponents`, SignalR and the Blazor Server circuits) does not run there. This page lists what works, what does not and why.

## What works

`HtmlRenderer` (`Microsoft.AspNetCore.Components.Web`) renders a component to an HTML string: parameters, `@foreach`, layouts and child content, `async` `OnInitializedAsync`, and streaming of the first render. It is covered by the smoke test `eng/pipelines/runtimelab/smoke-test-ssr`, which `test-packages.ps1` publishes and runs for `browser-wasm` (Node.js), `wasi-wasm` and `win-x64`.

```csharp
using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
await using HtmlRenderer renderer = new(services, NullLoggerFactory.Instance);

string html = await renderer.Dispatcher.InvokeAsync(async () =>
    (await renderer.RenderComponentAsync<Page>(ParameterView.FromDictionary(parameters))).ToHtmlString());
```

The project references the packages of the components and the compiler:

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishTrimmed>true</PublishTrimmed>
    <SelfContained>true</SelfContained>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.AspNetCore.Components.Web" Version="11.0.1" />
  </ItemGroup>
  <ItemGroup>
    <!-- A layout is created from its Type, which the components do not keep for the trimmer. -->
    <TrimmerRootAssembly Include="MyApp" />
  </ItemGroup>
</Project>
```

### Streaming

`renderer.BeginRenderingComponent<T>()` returns a root component: `ToHtmlString()` gives the markup of the render so far (for a page that awaits data, its "Loading..." state), and `await root.QuiescenceTask` completes when the page finished loading, after which `ToHtmlString()` gives the final markup. A Worker sends the first markup at once and a script that replaces the body once the final markup is ready. Do not await the writes to the `TransformStream` before returning the `Response`: the stream's back pressure deadlocks the request ("Worker hung"). Write from `ctx.waitUntil(...)`.

### Hosting

- **WASI**: the application renders in `Main` and writes to standard output (`wasmtime run`).
- **Node.js**: the same executable runs under Node.js, or the app exports a method with `[JSExport]` and the JavaScript host calls it with the path of the request.
- **Cloudflare Workers**: `WasmCloudflareWorkers` and `DotNetJsApi`, with the runtime started in the global scope of the Worker module (see [Cloudflare Workers](browser-size.md#cloudflare-workers)). A Durable Object that is evicted and created again runs in the same isolate and must reuse the runtime that is already started (`startDotnetOnWorkers` returns the first exports on a second call).

### Measurements (Cloudflare, issue #235)

| Worker | upload KiB / gzip | wasm raw / brotli | Worker startup | cold request CPU (median) | warm request CPU |
| --- | --- | --- | --- | --- | --- |
| `HtmlRenderer`, size defaults | 3264 / 1102 | 3.0 MiB / 0.71 MiB | 31 ms | 57 ms | 1-5 ms |
| same, with ICU, time zones and the switches on | 7774 / 2586 | 7.3 MiB / 1.75 MiB | 24 ms | 72 ms | 1-3 ms |
| Blazor template pages, `/` | 3586 / 1210 | 3.2 MiB / 0.78 MiB | 24-27 ms | 69 ms | 1-2 ms |
| the template's streamed `/weather` page | same | | | 74 ms | 2-3 ms |
| template inside a Durable Object | 3587 / 1210 | same | 18-19 ms | 63-70 ms (first request of an isolate) | 0-3 ms |

A cold request is the first one in an isolate. A Durable Object adds about 25 ms to a request for the hop. The Durable Objects run on the single-threaded runtime of their isolate, which renders about 500 requests per second of the template pages.

## What does not work

- **Kestrel and `WebApplication.Run()`**: on WASI the host stops in `KestrelServerImpl.StartAsync` with `PlatformNotSupportedException` from `Thread.Start`, because the single-threaded runtime cannot start threads. Beyond that, the targets have no inbound sockets to listen on: a Worker receives requests from the `fetch` handler, and Node.js and WASI hosts hand requests to the module through their own APIs.
- **SignalR, Blazor Server circuits and interactive server components**: they need `Microsoft.AspNetCore.SignalR` and `Components.Server` (`CircuitHost`, `ComponentHub`), which run on the ASP.NET Core host and threads. The framework pieces that a custom host would need (`RemoteRenderer`, `CircuitHost`) are internal to `Components.Server`.
- An interactive page can be built on `HtmlRenderer` and a `Renderer` subclass instead: the host keeps one renderer per circuit, dispatches events with `Renderer.DispatchEventAsync` and sends the new HTML to the client. The prototype did this over a Durable Object WebSocket with the hibernation API (about 2-3 ms of CPU per event, 73-145 KiB of GC heap per circuit), without `blazor.web.js`.

## Open

Running the real request pipeline (`MapRazorComponents` with a server that takes requests from the JavaScript host instead of a socket) is not verified. Publishing a project that references the ASP.NET Core shared framework for `wasi-wasm` needs the implementation assemblies of the framework next to the reference assemblies, because no runtime pack exists for these targets.
