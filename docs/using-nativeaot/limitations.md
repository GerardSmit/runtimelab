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
