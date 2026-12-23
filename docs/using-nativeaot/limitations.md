# Limitations of Native AOT Runtime

The native AOT .NET runtime form factor comes with a number of fundamental limitations and compatibility issues. The reasons 
behind them are discussed in length in 
the [.NET Runtime Form Factors](https://github.com/dotnet/designs/blob/main/accepted/2020/form-factors.md) roadmap.

The key limitations include:

- No dynamic loading (e.g. `Assembly.LoadFile`)
- No runtime code generation (e.g. `System.Reflection.Emit`)
- No C++/CLI, no built-in COM and WinRT interop support
- No [unconstrained reflection](reflection-in-aot-mode.md)

On single-threaded `wasi-wasm`, a blocking wait on something that is not complete yet depends on the
[WASI version](compiling.md) of the app:

- With `WasiVersion=p1` and `p2`, `Task.Wait`, `Task.Result`, `ManualResetEventSlim.Wait` and `SemaphoreSlim.Wait` throw
  `PlatformNotSupportedException`: there is no other thread to complete them. The preview 2 event loop could run inside of the
  wait like the one of `p3`, but the loop is upstream .NET code, which this repository keeps unchanged. Use `await`.
- With `WasiVersion=p3`, these waits, `Task.WaitAll` and `Task.WaitAny` run the event loop until they end. Work items and timers
  that become ready run on the stack of the wait. As they run on the same thread, they can enter a lock that the waiting code
  holds, and a wait ends only after the waits which started on top of it. `WaitHandle`, `Monitor.Wait` and `Thread.Sleep` don't
  run the event loop. The component model only allows waiting in `Main` and in async exports. Elsewhere, such as in a
  synchronous export of a library, a blocking wait throws `PlatformNotSupportedException`.

## Console on WASI

`Console.IsInputRedirected`, `Console.IsOutputRedirected` and `Console.IsErrorRedirected` report whether the standard stream is a terminal, which wasi-libc answers from `wasi:cli/terminal-stdin`, `terminal-stdout` and `terminal-stderr`. The window size (`Console.WindowWidth` and its siblings) and `Console.ReadKey` stay unsupported and throw `PlatformNotSupportedException`: WASI has no API for the size of a terminal and no raw terminal mode.

Asynchronous reads of standard input (`Console.In.ReadLineAsync`, `ReadAsync` on `Console.OpenStandardInput()`) wait in the event loop on preview 2, so timers and requests continue. On preview 1 (`WasiVersion=p1`) they block it until there is input. `Console.ReadLine` blocks it on both. On preview 3 (`WasiVersion=p3`), standard input is a stream of `wasi:cli/stdin@0.3.0`: asynchronous reads wait in the event loop, and so does `Console.ReadLine` wherever a blocking wait is possible (see above). On all versions, writes to standard output and error are synchronous.

## Dns on WASI

`Dns.GetHostAddresses`, `Dns.GetHostEntry` and their asynchronous and `Begin`/`End` forms resolve host names with `wasi:sockets/ip-name-lookup`. The host has to allow it (`wasmtime run -S allow-ip-name-lookup`). On preview 2 and preview 3 (`WasiVersion=p3`) the asynchronous forms wait for the host in the event loop, so timers and requests continue, and they can be canceled; preview 3 awaits `resolve-addresses` of `wasi:sockets/ip-name-lookup@0.3.0` for them. The synchronous forms block it, through the `getaddrinfo` of wasi-libc. Preview 1 (`WasiVersion=p1`, and threaded applications) has no name resolution. A reverse lookup (`Dns.GetHostEntry(IPAddress)`, `Dns.GetHostByAddress`) throws `PlatformNotSupportedException`, because WASI has no API to resolve an address to a name. `DnsResolver` is not available.

## Cryptography on WebAssembly

`browser-wasm` and `wasi-wasm` have no cryptographic library of the platform. Hashes, HMACs, `Rfc2898DeriveBytes`, `HKDF`, random numbers and `Aes` work. `AesGcm`, `AesCcm`, `ChaCha20Poly1305`, the other ciphers, and all asymmetric algorithms and certificates throw `PlatformNotSupportedException`.

`Aes` is a managed implementation, with CBC, ECB and CFB, for keys of 128, 192 and 256 bits. It is a port of the bitsliced `aes_ct64` of BearSSL, without table lookups or branches that depend on the key or the data, so that its time does not tell about them. Two things to know:

- It has no certification, such as FIPS 140.
- The source is constant-time. Neither the compiler nor the engine that runs the WebAssembly guarantees that for the machine code.

AES alone does not detect changed data. Use data protection, or a MAC over the IV and the ciphertext that you compare with `CryptographicOperations.FixedTimeEquals` before you decrypt.

The compiler can warn that `Aes.Create` is not supported on `browser` (CA1416), since the reference assemblies of .NET say so. The warning can be suppressed for these packages.
