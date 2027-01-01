## About

Kestrel does not run on WebAssembly: the host has the connections. This package has ASP.NET Core servers that take their requests from the host of an application that NativeAOT-LLVM compiles.

## How to Use

- `browser-wasm`, in Node.js or Cloudflare Workers: set `DotNetJsApi` to `true`, call `builder.WebHost.UseJSHostServer()` and hand the requests in with `dotnet.aspnetcore.js`, which is published with the application.
- `wasi-wasm`, in `wasmtime serve` and other hosts of `wasi:http`: set `WasiAspNetCoreServer` to `true`. The server takes the place of Kestrel by itself; `builder.WebHost.UseWasiHttpServer()` names it.

The package brings the reference to the ASP.NET Core shared framework. `docs/using-nativeaot/aspnetcore-server.md` in the repository describes both servers.
