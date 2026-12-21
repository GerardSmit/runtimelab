# Server-side rendering of Blazor components

Razor components can be rendered to HTML on the WebAssembly targets (WASI, Node.js and Cloudflare Workers) with `HtmlRenderer`, and an ASP.NET Core `WebApplication` with `MapRazorComponents` serves them when the server takes its requests from the host instead of listening on a socket. Kestrel, SignalR and the interactive Blazor Server circuits do not run there. This page lists what works, what does not and why.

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

### ASP.NET Core with `MapRazorComponents`

A `WebApplication` runs on WASI and Node.js (`browser-wasm`) when its server does not listen. The smoke test `eng/pipelines/runtimelab/smoke-test-aspnet-ssr` registers an `IServer` that keeps the `IHttpApplication<TContext>` it is started with, and a host method that builds the features of a request (`IHttpRequestFeature`, `IHttpResponseFeature`, `IHttpResponseBodyFeature` over a `MemoryStream`), calls `CreateContext`, `ProcessRequestAsync` and `DisposeContext`, and returns the status and the body. The test requests a routable page with a route parameter, a layout and a `@foreach` (`/hello/world`), a page with `[StreamRendering]` (the response has the "Loading..." markup followed by the replacement `<template>` of the finished page) and an unknown route (404). `test-packages.ps1` publishes and runs it for `browser-wasm` and `wasi-wasm`.

```csharp
WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.Services.AddSingleton<InProcessServer>();
builder.Services.AddSingleton<IServer>(sp => sp.GetRequiredService<InProcessServer>());
builder.Services.AddSingleton<IAntiforgery, NoAntiforgery>(); // see "What does not work"
builder.Services.AddRouting();
builder.Services.AddRazorComponents();
WebApplication app = builder.Build();
app.MapRazorComponents<App>().DisableAntiforgery();
await app.StartAsync();
```

Use `CreateEmptyBuilder`: `CreateBuilder` and `CreateSlimBuilder` add Kestrel.

What had to be done to get there:

- **References**: the ASP.NET Core shared framework has no runtime pack for `browser-wasm` and `wasi-wasm`. The project downloads the `linux-x64` runtime pack (the managed assemblies are portable) and references its implementation assemblies; it does not use the framework reference, because the reference assemblies would win over them. Set `<TrimmerRootAssembly>` for the application assembly, since the router finds the pages by reflection.
- **Size**: the smoke test is 16.4 MiB raw (3.8 MiB with brotli) as `browser-wasm` and 19.3 MiB raw (4.1 MiB with brotli) as `wasi-wasm`. The trimmer cannot remove much of the framework, because the Razor components endpoints are not trim-safe (`AddRazorComponents` is marked as requiring unreferenced code).
- **Hashing and random numbers on WASI**: `System.Security.Cryptography` was the "platform not supported" assembly on WASI, and Blazor hashes with SHA-256 for its persistent component state and the antiforgery cookie name. The assembly is now built for `net11.0-wasi` with the managed hashes and the random number generator of the browser build.
- **Workers**: the host must not be built in the global scope of the Worker, because starting it generates random values, which Workers does not allow there ("Disallowed operation called within global scope", from `crypto.getRandomValues`). Build it in the first request. Checked locally in workerd, not on Cloudflare: the three routes return the same output as on Node.js; the first request took about 2.5 s (it compiles and starts everything), later requests 55-180 ms. The module is 12.2 MiB (2.8 MiB with brotli, 4.3 MiB with gzip), against 3.2 MiB for `HtmlRenderer`, so a Worker that uses the host needs the paid plan.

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

The first failure of each target when running the full pipeline, in the order they were met:

| Step | WASI | Node.js | Workers |
| --- | --- | --- | --- |
| `WebApplication.Run()` with Kestrel | `PlatformNotSupportedException` from `Thread.Start` in `KestrelServerImpl.StartAsync` | not run: no listening socket | not run: a Worker is driven by `fetch` |
| First request through the custom `IServer` | `PlatformNotSupportedException: System.Security.Cryptography is not supported on this platform` (`SHA256.HashData`, called by the antiforgery options and the persistent component state); fixed, see above | none | none |
| Default antiforgery services (`UseAntiforgery()`) | the `GetAndStoreTokens` call of every Razor component request creates a data protection key: `FileSystemXmlRepository` needs a writable `/tmp`, and the ephemeral provider needs AES | `PlatformNotSupportedException: Algorithm 'Aes' is not supported on this platform` (`ManagedAuthenticatedEncryptor`) | the same as Node.js |
| Host started in the global scope | n/a | n/a | `Disallowed operation called within global scope` (random values); build the host in the first request |

- **Kestrel and `WebApplication.Run()`**: the single-threaded runtime cannot start threads, and the targets have no inbound sockets to listen on: a Worker receives requests from the `fetch` handler, and Node.js and WASI hosts hand requests to the module through their own APIs. Use a server that takes the requests from the host: on Node.js and Cloudflare Workers, the one of `DotNetJsAspNetCoreServer` (see [ASP.NET Core on a JavaScript host](aspnetcore-server.md)); on WASI, one like the smoke test's.
- **Antiforgery and data protection**: AES is not supported on `browser-wasm` and `wasi-wasm`, so the default `IAntiforgery` fails on the first Razor component request, even for a page without a form. The smoke test registers an `IAntiforgery` that never protects a token and disables the antiforgery check of the endpoint. A page with a form cannot be posted back safely until AES works (issue #537).
- **Shared framework reference**: the project needs the extra target that references the implementation assemblies (issue #536).
- **SignalR, Blazor Server circuits and interactive server components**: they need `Microsoft.AspNetCore.SignalR` and `Components.Server` (`CircuitHost`, `ComponentHub`), which run on the ASP.NET Core host, a connection transport and threads. The framework pieces that a custom host would need (`RemoteRenderer`, `CircuitHost`) are internal to `Components.Server`. Issue #534.
- An interactive page can be built on `HtmlRenderer` and a `Renderer` subclass instead: the host keeps one renderer per circuit, dispatches events with `Renderer.DispatchEventAsync` and sends the new HTML to the client. The prototype did this over a Durable Object WebSocket with the hibernation API (about 2-3 ms of CPU per event, 73-145 KiB of GC heap per circuit), without `blazor.web.js`.

## Open

- A server for the incoming HTTP handler of WASI.
- AES, for the default antiforgery and data protection services: issue #537.
- The runtime pack of the shared framework for the WebAssembly targets: issue #536.
- Interactive server components over SignalR: issue #534.
