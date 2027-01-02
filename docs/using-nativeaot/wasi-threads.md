# Threads on WASI (experimental)

Setting `WasmEnableThreads` to `true` builds a `wasi-wasm` app with managed threads. There are two kinds, both experimental:

| | wasi-threads | cooperative threads |
| --- | --- | --- |
| Properties | `WasmEnableThreads` | `WasmEnableThreads` and `WasiVersion=p3` |
| Threads | run in parallel | one runs at a time, and the others run when it waits |
| Output | a WASI preview 1 core module | a WASI preview 3 component |
| wasmtime | 46 or older | 52, with `-W component-model-threading=y` |

Most of this page is about [wasi-threads](https://github.com/WebAssembly/wasi-threads) (`wasm32-wasip1-threads`), the only way to run code in parallel within a module. What comes after it is not usable yet (see [the road to component model threads](#the-road-to-component-model-threads)).

## Cooperative threads on preview 3

```xml
<PropertyGroup>
  <WasmEnableThreads>true</WasmEnableThreads>
  <WasiVersion>p3</WasiVersion>
  <InvariantGlobalization>true</InvariantGlobalization>
</PropertyGroup>
```

```bash
wasmtime run -W component-model-threading=y app.wasm
```

Each managed thread is a [cooperative thread](https://github.com/WebAssembly/component-model/blob/main/design/mvp/Concurrency.md) of the component model, through the `pthread` functions of the preview 3 C library (WASI SDK 35). Use this for code that needs threads or blocking waits but not more than one processor: `Thread`, `Monitor.Wait`, `ManualResetEvent`, `SemaphoreSlim.Wait`, `Task.Wait` and the thread pool work as on other platforms.

- **Only one thread runs at a time.** Another one runs when it blocks, sleeps or yields (`Thread.Yield`, `SpinWait`, or a `WaitOne(0)` or `Join(0)` that fails). A loop that does none of these, such as `while (!_flag) { }`, never sees what another thread would do. `Environment.ProcessorCount` is 1.
- **The stack of the host is smaller than that of a thread.** A deep recursion can stop the app with "call stack exhausted" before .NET notices, which it otherwise does for continuations of tasks. With wasmtime, `-W max-wasm-stack=8388608 -W async-stack-size=16777216` gives each thread more.
- **Libraries see threads.** `RuntimeFeature.IsMultithreadingSupported` is true, since another thread can end a wait.
- **One thread waits for the host.** It gets the results of all async functions of WASI, and what awaits them runs on the thread pool. An async `Main` blocks its thread until the task completes, and timers have a thread of their own. `HttpClient`, sockets, name resolution and async imports and exports work as [without threads](compiling.md#webassembly-application-configuration). Here a thread can block too, so the synchronous methods of `Socket`, `TcpClient`, `UdpClient`, `NetworkStream` and `Dns` work, with their timeouts.
- **Exports run on the thread pool.** An async export returns to the host while its method runs, so a method that blocks does not hold up other calls. This includes the requests of the [ASP.NET Core server](aspnetcore-server.md), where `app.Run()` can block as well. A synchronous export runs on the thread of the caller and can't wait: a blocking wait there throws `PlatformNotSupportedException`.
- **Some socket options are missing.** An option that `wasi:sockets` 0.3 does not have fails with `SocketException`. Without threads, such a socket becomes one of preview 2.
- **No ICU.** The prebuilt ICU libraries have another ABI, so the build stops without `InvariantGlobalization`.
- **The runtime is a package of its own**, `runtime.multithread-p3.wasi-wasm.Microsoft.DotNet.ILCompiler.LLVM`, because each thread has its own stack pointer. Native libraries of the app need the target `wasm32-wasip3` too; `wasm-ld` rejects others.

"Hello world" is 90 KB larger than on preview 3 without threads, and two threads that wake each other take about 3.5 µs for a round trip on wasmtime 52.0.1.

## wasi-threads

Because wasi-threads is a preview 1 feature, an app with wasi-threads can't use the preview 2 APIs: a module that imports one fails to start. The threaded build leaves them out:

- It has no sockets or name resolution, and `HttpClient` calls that need `wasi:http` throw `PlatformNotSupportedException`.
- An async `Main` blocks the main thread until its task completes, like on other platforms with threads, instead of running the preview 2 event loop (`wasi:io/poll`). Timers and the thread pool run on their own threads.
- Awaiting a preview 2 pollable from generated WASI bindings (through `Thread.RegisterWasiPollableHandle`) throws `PlatformNotSupportedException`.

## Why not on preview 2 and 3

Preview 2 and 3 apps are components, and wasi-threads was never defined for components. Threads that run in parallel need the shared-everything-threads proposal there, which no host has yet (see [below](#the-road-to-component-model-threads)). Preview 3 has [cooperative threads](#cooperative-threads-on-preview-3).

Without either, `Thread.Start` throws `PlatformNotSupportedException`. `async` methods, timers, `Task.Run` and the thread pool work: the event loop runs them in turns on the one thread. To use more processors, let the host run more instances of the component, as `wasmtime serve` does for requests.

## Running a threaded app

A threaded app needs a runtime with wasi-threads and shared memory. With wasmtime:

```bash
wasmtime run -W threads=y,shared-memory=y -S threads=y app.wasm
```

### Which wasmtime versions work

| wasmtime | wasi-threads |
| --- | --- |
| 45 and 46 | works, with a warning that `-S threads` becomes an error in 47 |
| 47 and later | removed, `-S threads` is an error |
| 36.x (long-term support) | works, but without `-W shared-memory=y`, which it doesn't know: `wasmtime run -W threads=y -S threads=y app.wasm` |

Wasmtime [removed wasi-threads in 47](https://github.com/bytecodealliance/wasmtime/issues/13558); 46 is the last release that has it. Its project keeps patching the 36 long-term support release for about another year, which is the way to stay on wasi-threads that long; the test launchers and CI don't use it.

The repository pins one wasmtime for all the WASI tests (`src/mono/wasi/wasmtime-version.txt`, the same as .NET 11 itself). Threaded WASI has its own pin in `eng/pipelines/runtimelab/wasmtime-threads-version.txt` (46.0.3, the last 46 release), so moving the main pin past 46 doesn't break the threaded jobs. The jobs install it with `eng/pipelines/runtimelab/install-wasmtime.ps1 -Threads` (the `wasmtime-threads` input of the `install-wasm-tools` action).

The test launchers (`eng/testing/FindWasmHostExecutable.sh` and `.cmd`, used with `WASM_ENABLE_THREADS=true`) and the threaded GC test and benchmark scripts check the version and stop with an error that names the problem when `wasmtime` is 47 or later, instead of failing in the runtime. To run the threaded tests locally, put a wasmtime 45 or 46 first on `PATH`.

Other runtimes with wasi-threads work as well, for instance WAMR built with `WAMR_BUILD_LIB_WASI_THREADS=1`, but none is part of CI.

## Number of processors

WASI has no API for the number of processors, so the runtime can't tell. A threaded app reports 4 by default, so `Environment.ProcessorCount`, the thread pool's minimum worker count and the garbage collector's heuristics don't see a single processor. Set the `WasmProcessorCount` MSBuild property to change it at build time:

```xml
<PropertyGroup>
  <WasmEnableThreads>true</WasmEnableThreads>
  <WasmProcessorCount>8</WasmProcessorCount>
</PropertyGroup>
```

The `DOTNET_PROCESSOR_COUNT` environment variable overrides the value at run time (`wasmtime run --env DOTNET_PROCESSOR_COUNT=2 ...`). An app that is not threaded reports 1 unless it sets `WasmProcessorCount` too.

The runtime can't create more threads than the host allows: the number is what the app assumes, not a measurement. Set it to what the machine that runs the app has.

## The road to component model threads

wasi-threads only exists for WASI preview 1 and is a legacy proposal. Its successor is the [shared-everything-threads](https://github.com/WebAssembly/shared-everything-threads) proposal with threads in the component model, which is not usable yet: wasmtime tracks it in [bytecodealliance/wasmtime#9466](https://github.com/bytecodealliance/wasmtime/issues/9466) and still lists it as not implemented. The WASI SDK has no target for it either.

Until then, threaded WASI that runs in parallel stays on wasi-threads and a wasmtime version up to 46. When wasmtime and the WASI SDK can run and build shared-everything-threads modules, threaded WASI moves to them and can use the preview 2 and 3 APIs.
