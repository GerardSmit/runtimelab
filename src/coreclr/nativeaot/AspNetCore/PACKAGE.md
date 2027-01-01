## About

Kestrel does not run on WebAssembly: the host has the connections. This package has ASP.NET Core servers that take their requests from the host of an application that NativeAOT-LLVM compiles.

## How to Use

- `browser-wasm`, in Node.js or Cloudflare Workers: set `DotNetJsApi` to `true` and hand the requests in with `dotnet.aspnetcore.js`, which is published with the application. `builder.WebHost.UseJSHostServer()` names the server.
- `wasi-wasm`, in `wasmtime serve` and other hosts of `wasi:http`: set `WasiAspNetCoreServer` to `true`. `builder.WebHost.UseWasiHttpServer()` names the server.

In an application that names no server, the one of its host takes the place of Kestrel.

The package brings the reference to the ASP.NET Core shared framework. `docs/using-nativeaot/aspnetcore-server.md` in the repository describes both servers.
