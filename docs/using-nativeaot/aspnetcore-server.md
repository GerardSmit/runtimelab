# ASP.NET Core on a WebAssembly host

Kestrel does not run on the WebAssembly targets: the runtime has one thread, and the host owns the connections. The package `GerardSmit.NativeAOT.LLVM.AspNetCore` has servers that get their requests from the host instead:

- `browser-wasm`, in [a JavaScript host](#javascript-hosts) (Node.js, Cloudflare Workers): `UseJSHostServer`
- `wasi-wasm`, in [a WASI host](#wasi-hosts) (`wasmtime serve`): `UseWasiHttpServer`

In releases after 11.0.1-llvm.6, an application that names no server, such as the one of `dotnet new web`, [gets the one of its host](#applications-that-name-no-server). With 11.0.1-llvm.6, it has to name the server as shown below.

The MSBuild SDK for web projects references this package, and sets the property that selects the host for each target:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM.Web/11.0.1-llvm.6">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

An application that names its servers can run on all targets too, with Kestrel on the native ones:

```csharp
using DotNetJs.AspNetCore;
using Wasi.AspNetCore;

WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
if (OperatingSystem.IsWasi())
    builder.WebHost.UseWasiHttpServer();
else if (OperatingSystem.IsBrowser())
    builder.WebHost.UseJSHostServer();
else
    builder.WebHost.UseKestrelCore();
builder.Services.AddRoutingCore();

WebApplication app = builder.Build();
app.MapGet("/", () => "Hello");

// With 11.0.1-llvm.6, a JavaScript host hands in requests when Main has returned. Later releases can use "await app.RunAsync()".
await app.StartAsync();
if (!OperatingSystem.IsBrowser())
    await app.WaitForShutdownAsync();
```

In a project of another SDK, add the package, which brings the reference to the ASP.NET Core shared framework, and set `DotNetJsApi` or `WasiAspNetCoreServer` as shown below. With the SDK `GerardSmit.NativeAOT.LLVM`, it needs no version; [without one of these SDKs](manual-setup.md), use the version of the compiler packages.

```xml
<ItemGroup>
  <PackageReference Include="GerardSmit.NativeAOT.LLVM.AspNetCore" />
</ItemGroup>
```

### Applications that name no server

With `DotNetJsApi` or `WasiAspNetCoreServer`, releases after 11.0.1-llvm.6 run an unchanged application of `dotnet new web` or `dotnet new webapiaot`:

- The server of the host takes the place of Kestrel, or of no server, when the host is built. A server of your own (`IServer`) stays.
- The compiler leaves Kestrel out: `UseKestrel`, `UseKestrelCore` and `ConfigureKestrel`, which `CreateBuilder` calls too, do nothing. Limits and endpoints that an application sets for Kestrel have no effect.
- `app.Run()` works, but it [returns to the host early](#apprun).
- The console logger, which `CreateSlimBuilder` adds, works without a thread: it writes each line when it is logged, so a slow console holds up the request. `AddConsole`, `AddSimpleConsole`, `AddSystemdConsole` and `AddJsonConsole` work too. `CreateBuilder` adds no console logger on these targets.

The builder decides the size of a minimal application with one endpoint:

| Builder | `browser-wasm` | `wasi-wasm` |
|---|---|---|
| `CreateBuilder`, as in the template | 11.4 MB | 14.5 MB |
| the same with Kestrel, as in 11.0.1-llvm.6 | 13.5 MB | 17.1 MB |
| `CreateSlimBuilder` | 9.8 MB | 12.7 MB |
| `CreateEmptyBuilder` and `AddRoutingCore` | 9.3 MB | 12.1 MB |

The application of `dotnet new webapiaot`, which also has JSON and OpenAPI but no culture data, is 10.6 MB for `browser-wasm` and 11.9 MB for `wasi-wasm`.

### app.Run()

`app.Run()` blocks until the host stops, which a call of a WebAssembly host cannot do. The server ends that wait with a `HostAbortedException` that leaves `Main`, and goes on without it. The application serves requests as with `await app.RunAsync()`, but what comes after `Run` in `Main` happens when the application has started instead of when it stops:

```csharp
try
{
    app.Run();
}
catch (Exception ex) when (ex is not HostAbortedException) // Without the filter, this logs a crash at startup.
{
    Log.Fatal(ex, "The application failed");
}
finally
{
    Log.CloseAndFlush(); // Closes the log when the application has started.
}
```

With `await app.RunAsync()` instead of `app.Run()`, the `finally` block runs when the host stops, as does the end of a `using` declaration in `Main`.

Any other synchronous wait in `Main` after the server has started, such as `task.Wait()`, ends the same way. The application then stops with an error that says to use `await`. Before the server has started, such waits work on WASI preview 3 only.

In the browser, `runMain` completes when `Main` has ended or the server has started, whichever comes first. So `await app.RunAsync()` does not hold it up, and the exit code of a `Main` that goes on is lost. A `Main` that fails after the server has started stops the application.

Two settings of a browser application change this. With `WasmEnableJspi`, the wait of `app.Run()` keeps `runMain` waiting, so use `await app.RunAsync()`. With `WasmEnableThreads`, the application has to call `UseJSHostServer` and `await app.StartAsync()`, and return from `Main`.

### The ASP.NET Core shared framework

There is no runtime pack of the shared framework for WebAssembly. The compiler package takes the assemblies from the .NET SDK that builds the application, which includes the shared framework for its own platform; they are portable. So nothing is downloaded for it, and its version is the one of the SDK. This works for each project that has the framework reference, also without a server of this package.

Some SDKs, such as those of a Linux distribution or a container image, can come without the shared framework, or with one that the compiler does not accept (for example compiled as a composite image). To use other assemblies in that case, or for a fixed version, set `IlcAspNetCoreFrameworkPath` to their directory. The runtime packs of other platforms have them, such as `runtimes/linux-x64/lib/net11.0` of the package `Microsoft.AspNetCore.App.Runtime.linux-x64`.

## JavaScript hosts

A Cloudflare Worker gets its requests from its `fetch` handler, and a Node.js program from its `http` module. An application that is started through the JS runtime (`DotNetJsApi`) uses `UseJSHostServer`. The SDK for web projects sets it for `browser-wasm`; in others:

```xml
<PropertyGroup>
  <OutputType>Exe</OutputType>
  <DotNetJsApi>true</DotNetJsApi>
</PropertyGroup>
```

The package publishes `dotnet.aspnetcore.js` next to the application; set `DotNetJsAspNetCoreServer` to `false` to leave it out. `Main` is the usual one, and can name the server of the host:

```csharp
using DotNetJs.AspNetCore;

WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseJSHostServer();
builder.Services.AddRouting();
builder.Services.AddRazorComponents();
WebApplication app = builder.Build();
app.MapRazorComponents<App>();
app.MapPost("/echo", async context => await context.Request.Body.CopyToAsync(context.Response.Body));
await app.StartAsync();
```

`CreateEmptyBuilder` makes the smallest application. With 11.0.1-llvm.6, `CreateBuilder` and `CreateSlimBuilder` add Kestrel, and `Main` may not call `app.Run()` or await `app.RunAsync()`.

### Node.js

```js
import { createServer } from "node:http";
import { dotnet } from "./dotnet.js";
import { createNodeRequestListener, serverAssembly } from "./dotnet.aspnetcore.js";

const { runMain, getAssemblyExports } = await dotnet.withMainAssembly("MyApp").create();
await runMain("MyApp", []);
createServer(createNodeRequestListener(await getAssemblyExports(serverAssembly))).listen(8080);
```

### Cloudflare Workers

With `WasmCloudflareWorkers`, the generated `workerd.capnp` lists `dotnet.aspnetcore.js` as a module. The ASP.NET Core host generates random values when it starts, which the global scope of a Worker may not, so start the runtime in the first request:

```js
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";
import { createFetchHandler, serverAssembly } from "./dotnet.aspnetcore.js";

let handle;
export default {
    fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async keepUntil => {
        handle ??= createFetchHandler(await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "MyApp", exportsAssemblyName: serverAssembly }));
        return handle(request, keepUntil);
    })
};
```

`serverAssembly` is the name of the assembly with the server, whose JS exports hand the requests in. `createFetchHandler` works with any host that has the `Request` and `Response` of the Fetch API. The body of the response streams after the handler has returned; `keepUntil` keeps the timers of the runtime working in the request until the body has been read.

### How requests are handled

- The request headers and body are handed in when the request starts. The body is read completely first, so a request body is not streamed.
- The status and headers are handed back when the response starts: on its first write or flush, or when the request ends. The callbacks of `Response.OnStarting` run before that and can still set headers.
- The body is handed back as it is written, as Kestrel sends it; what was written while the host had not read yet comes as one chunk. Streaming rendering (`[StreamRendering]`) sends the first markup at once and the rest when the page is done. Nothing waits for the client to read a chunk, so a large body that the client reads slowly is buffered.
- A request that fails before its response starts gets an empty 500, as with Kestrel. One that fails later ends its body with an error.
- When the client goes away, `HttpContext.RequestAborted` is cancelled.
- Synchronous writes are refused unless `AllowSynchronousIO` is set.

### Interactive server components

Blazor Server runs on this server in Node.js: `AddInteractiveServerComponents`, `AddInteractiveServerRenderMode` and pages with `@rendermode InteractiveServer`. `blazor.web.js` connects the circuit to the SignalR hub of Blazor over long polling (WebSockets are not supported, see below), so each event is a request. The smoke test `eng/pipelines/runtimelab/smoke-test-blazor-server` prerenders a counter page, connects its circuit from a headless Chrome and clicks it three times: the circuit connects in about 1 s and a click takes 40-120 ms locally.

- **Data protection**: the circuit ids and the markers of prerendered components are protected with ASP.NET Core data protection, whose keys are in memory by default: see [data protection keys](#data-protection-keys).
- **JSON**: Blazor Server serializes with reflection based `System.Text.Json` (the JS initializers of the circuit, JS interop). Set `JsonSerializerIsReflectionEnabledByDefault` to `true`, as the Blazor WebAssembly SDK does; a trimmed application turns it off.
- **blazor.web.js** is a static web asset of the Web SDK, which publishes it to `wwwroot/_framework`; the host serves it as a file.
- **Size**: the module of the smoke test is 20.8 MiB raw (7.0 MiB with gzip), against 15.6 MiB for the same host with Razor components only.
- **Cloudflare Workers**: the requests of a circuit must reach the same isolate, which only a Durable Object gives.

### Not supported

- WebSockets and other upgraded connections (`IHttpUpgradeFeature`, `IHttpWebSocketFeature`).
- A streamed request body, HTTP/2 and trailers.
- Several hosts in one application: the last server started gets the requests.

## WASI hosts

A WASI host such as `wasmtime serve` runs a component that exports the handler of `wasi:http`, and calls it with each request. `WasiAspNetCoreServer` makes such a component. The SDK for web projects sets it for `wasi-wasm`; in others:

```xml
<PropertyGroup>
  <OutputType>Exe</OutputType>
  <WasiAspNetCoreServer>true</WasiAspNetCoreServer>
</PropertyGroup>
```

`WasiVersion` selects the version of the handler; the application is the same for both:

- `p2`, the default, exports `wasi:http/incoming-handler` 0.2. An instance handles one request at a time.
- `p3` exports `wasi:http/handler` 0.3, an async function, so an instance handles many requests at the same time. It is experimental and needs wasmtime 48 or later: earlier versions with preview 3 can lose requests under load.

The property exports the handler of the server and links a component without a `wasi:cli/run` export, so `wasmtime run` cannot start it. Without the property, the package changes nothing in a WASI application. `Main` is the usual one, and can name the server of the host:

```csharp
using Wasi.AspNetCore;

WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseWasiHttpServer();
builder.Services.AddRouting();
WebApplication app = builder.Build();
app.MapGet("/", () => "Hello from WASI");
await app.RunAsync();
```

```
wasmtime serve -S cli -O pooling-allocator=n --dir .::/ MyApp.wasm
```

- `-S cli` gives the component the interfaces of `wasi:cli`, which the C library uses.
- `--dir` gives it a directory. The ASP.NET Core host fails to start when its content root, which is `/` by default, does not exist.
- `-O pooling-allocator=n` turns off the pool that `wasmtime serve` allocates instances from. Every application needs it, also the one above, because the default limits of the pool are too low: 20,000 table elements and 1 MiB of metadata for an instance. Otherwise `wasmtime serve` stops with "does not fit in pooling allocator requirements". The application above needs 26,293 table elements, and the smoke test, which has Razor components, 40,965 and 1.26 MiB. To keep the pool, raise its limits instead: `-O pooling-table-elements=50000 -O pooling-max-core-instance-size=2097152`.
- The runtime starts when the host creates an instance, and the first request of the instance runs `Main` until it has started the server. Requests that come in meanwhile wait for that. On preview 2, `wasmtime serve` creates an instance for each request by default, so nothing the application keeps in memory is there for the next one. On preview 3 it uses an instance for more requests, also at the same time, and stops it after a number of them or when it is idle: do not rely on either.
- Use `await app.RunAsync()` rather than `app.Run()`, see [above](#apprun).
- If `Main` fails or returns without starting the server, the component traps, and the host answers the request with an error.

Requests are handled as on a JavaScript host, except that bodies stream both ways:

- The request body is read from the host as the application reads it. The host does not tell whether a request without a `Content-Length` has a body, so `IHttpRequestBodyDetectionFeature.CanHaveBody` is then true for the methods that usually have one (`POST`, `PUT`, `PATCH`).
- A write to the response waits until the host takes more, so a slow client does not make the application buffer the response.
- On preview 2, concurrent requests get instances of their own. On preview 3, they can share the services and static state of an instance, as in any other ASP.NET Core application. Everything still runs on one thread, so a request that computes without awaiting holds up the others.
- Work that the application leaves running after a request only goes on while the instance handles another one.
- On preview 3, what the application writes synchronously before the host has the response is buffered.
- When the client goes away, the next read or write notices it and cancels `HttpContext.RequestAborted`.
- `Connection`, `Transfer-Encoding` and the other headers of the connection are the host's, and are left out of the response.

WebSockets and trailers are not supported. Applications with wasi-threads (`WasmEnableThreads` without `WasiVersion=p3`) use WASI preview 1, which has no `wasi:http`. Those with the [cooperative threads](wasi-threads.md#cooperative-threads-on-preview-3) of preview 3 can use the server: `Main` has a thread of its own there and can block it.

## Data protection keys

ASP.NET Core protects antiforgery tokens, the state of Blazor Server and authentication cookies with data protection. It works with the default services on all hosts, but the default place for its keys does not: a JavaScript host has no files that stay, and a WASI host only has the directories that it is given. The servers of this package then keep the keys in memory, and write a warning to the standard error for each new key:

```
warning: The new data protection key is only in memory. ...
```

What was protected with such a key is not valid after a restart or in another instance. That matters most where instances are short: `wasmtime serve` creates one for each request with preview 2, so no form would be accepted, and Cloudflare starts new isolates at any time.

- **WASI**: give the component a directory, and name it in the application:

  ```csharp
  builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo("/keys"));
  ```

  ```
  wasmtime serve -S cli -O pooling-allocator=n --dir keys::/keys --dir tmp::/tmp app.wasm
  ```

  ASP.NET Core writes a key to a temporary file first, so `/tmp` has to exist as well. Without `PersistKeysToFileSystem`, it uses `.aspnet/DataProtection-Keys` in the directory that `HOME` names, or in `/`, if it can create that.
- **JavaScript hosts**: register an `IXmlRepository` of the application, which keeps the keys where the host has storage, such as a file through JS interop in Node.js or a key-value store of the Worker:

  ```csharp
  builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new MyKeyRepository());
  ```

The keys are not encrypted there: on these targets ASP.NET Core has no service of the platform for that. Whoever can read the keys can forge tokens and cookies, so keep others from reading them, or encrypt them in an `IXmlEncryptor` of the application.

The encryption is a managed implementation of AES, see [cryptography on WebAssembly](limitations.md#cryptography-on-webassembly).
