# Limitations of Native AOT Runtime

The native AOT .NET runtime form factor comes with a number of fundamental limitations and compatibility issues. The reasons 
behind them are discussed in length in 
the [.NET Runtime Form Factors](https://github.com/dotnet/designs/blob/main/accepted/2020/form-factors.md) roadmap.

The key limitations include:

- No dynamic loading (e.g. `Assembly.LoadFile`)
- No runtime code generation (e.g. `System.Reflection.Emit`)
- No C++/CLI, no built-in COM and WinRT interop support
- No [unconstrained reflection](reflection-in-aot-mode.md)

## Console on WASI

`Console.IsInputRedirected`, `Console.IsOutputRedirected` and `Console.IsErrorRedirected` report whether the standard stream is a terminal, which wasi-libc answers from `wasi:cli/terminal-stdin`, `terminal-stdout` and `terminal-stderr`. The window size (`Console.WindowWidth` and its siblings) and `Console.ReadKey` stay unsupported and throw `PlatformNotSupportedException`: WASI has no API for the size of a terminal and no raw terminal mode.

Asynchronous reads of standard input (`Console.In.ReadLineAsync`, `ReadAsync` on `Console.OpenStandardInput()`) wait in the event loop on preview 2, so timers and requests continue. On preview 1 (`WasiVersion=p1`) they block it until there is input. `Console.ReadLine` blocks it, and writes to standard output and error are synchronous.

## Dns on WASI

`Dns.GetHostAddresses`, `Dns.GetHostEntry` and their asynchronous and `Begin`/`End` forms resolve host names with `wasi:sockets/ip-name-lookup`, through the `getaddrinfo` of wasi-libc. The host has to allow it (`wasmtime run -S allow-ip-name-lookup`). On preview 2 the asynchronous forms wait for the host in the event loop, so timers and requests continue, and they can be canceled. The synchronous forms block it. A reverse lookup (`Dns.GetHostEntry(IPAddress)`, `Dns.GetHostByAddress`) throws `PlatformNotSupportedException`, because WASI has no API to resolve an address to a name. `DnsResolver` is not available.
