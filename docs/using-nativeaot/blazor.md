# Blazor WebAssembly with NativeAOT-LLVM

In a project of the Blazor WebAssembly template, replace the SDK. The rest of the project stays as it is, and `dotnet publish` compiles it, and gets [Emscripten](prerequisites.md#emscripten-sdk) if none is installed. `dotnet build` and `dotnet run` don't need it.

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM.BlazorWebAssembly/11.0.1-llvm.6">
```

The Blazor smoke test (`eng/pipelines/runtimelab/smoke-test-blazor`) publishes the project template with the packages and drives it in a headless Chrome. It covers rendering, routing, events, an HTTP fetch, `IJSRuntime` calls in both directions (static and instance `[JSInvokable]` methods, `DotNetObjectReference`), forms with validation, route and query string parameters, cascading values, generic components, JavaScript initializers (`lib.module.js`), localization with satellite assemblies, and the service worker assets manifest (`ServiceWorkerAssetsManifest`) of the PWA template. Server-side rendering is covered by `smoke-test-ssr`.

## JSON

All pages of the template work as they are, also the weather page, which reads JSON with `GetFromJsonAsync<WeatherForecast[]>`. The publish warns about that call (`IL3050`), and the warning is worth a look: this kind of JSON uses reflection, and it only works for types whose code the compiler has seen. The normal Blazor publish has no such warning, because its runtime can interpret the code that is missing.

A class with a parameterless constructor and properties that can be set works, as in the template. A `record` with parameters, or another type that gets its values through its constructor, can fail: the page shows its error bar, and the console says "is missing native code or metadata". A source generated `JsonSerializerContext` works for these types too, and removes the warning. Put the type and the context in a `.cs` file, because the source generator does not see types in `.razor` files:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

public record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WeatherForecast[]))]
internal partial class AppJsonContext : JsonSerializerContext;
```

```csharp
forecasts = await Http.GetFromJsonAsync("sample-data/weather.json", AppJsonContext.Default.WeatherForecastArray);
```

The publish also has a warning `IL3053` for each of the four Blazor libraries. The app can't change those. They are about the same kind of JSON: in calls to and from JavaScript (see [limitations](#limitations)), in persisted state and in the parameters of components that a server prerenders.

## Blazor Web App

The client project of a Blazor Web App (`InteractiveWebAssembly` render mode) is compiled with NativeAOT-LLVM like any other Blazor WebAssembly project: use the SDK in the client project. The server project is a regular ASP.NET Core project (`Microsoft.NET.Sdk.Web`) that runs on the .NET of the host. It references the client project, so the files of the compiled client (the loader, the WebAssembly module) are published as static web assets of the server, and nothing else is needed on the server.

`smoke-test-blazor-webapp` is such an application: the server prerenders a page, and a headless Chrome checks that the HTML which arrives has the rendered component, that the component then renders again in WebAssembly, and that a click handler updates it. The server and the client are tested together; the client alone is covered by `smoke-test-blazor`.

## Limitations

- **Lazy loading.** `BlazorWebAssemblyLazyLoad` has no meaning when all assemblies are compiled into one module. The build stops with error `BLAZORSDK1001` ("Unable to find 'X.wasm' to be lazy loaded later"). Remove the item; the assembly is part of the application.
- **Reflection based JSON in JS interop.** `IJSRuntime` serializes with reflection based `System.Text.Json`. A type that needs a generic converter instantiated only at run time fails with "is missing native code or metadata": for example a result type that is a record with a parameterized constructor. Use classes with a parameterless constructor and settable properties, or a source generated `JsonSerializerContext`. The publish reports the same risk as IL3050 warnings.
