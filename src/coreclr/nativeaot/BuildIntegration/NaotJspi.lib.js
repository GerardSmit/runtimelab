// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used with "WasmEnableJspi": the imports that a blocking wait of the browser's main thread calls (see
// WasmJspi.Browser.cs). They are asynchronous, so with JSPI the engine suspends the WebAssembly stack until the
// returned promise settles, and the event loop runs in the meantime.
addToLibrary({
    // Suspends until the promise settles. The runtime stays alive meanwhile: Emscripten exits the runtime after an
    // event callback when nothing keeps it alive, which with "EXIT_RUNTIME" (threaded builds) would run the exit
    // handlers under the suspended Main.
    $naotJspiSuspend__deps: ['$runtimeKeepalivePush', '$runtimeKeepalivePop'],
    $naotJspiSuspend: (promise) => {
        runtimeKeepalivePush();
        return promise.finally(runtimeKeepalivePop);
    },

    // Gives a turn of the event loop, which runs the timers, thread pool work items and promise callbacks of the
    // single-threaded runtime, and creates and loads the web workers of new threads on the multithreaded runtime.
    NaotJspi_YieldToEventLoop__deps: ['$naotJspiSuspend'],
    NaotJspi_YieldToEventLoop__async: true,
    NaotJspi_YieldToEventLoop: () => naotJspiSuspend(new Promise(resolve => setTimeout(resolve, 0))),

    // The multithreaded runtime (WasmJspi.Browser.Threads.cs): waits until the 32-bit value at the address is not the
    // expected one or another thread wakes the address, like a futex. Returns 0 when the timeout elapsed, else 1. A
    // value that already changed returns without suspending. Without "Atomics.waitAsync", it gives a turn of the event
    // loop and returns 1, which the callers treat as a spurious wakeup.
    NaotJspi_WaitOnAddress__deps: ['$wasmMemory', '$naotJspiSuspend'],
    NaotJspi_WaitOnAddress__async: true,
    NaotJspi_WaitOnAddress: (address, expectedValue, timeoutMilliseconds) => {
        if (typeof Atomics.waitAsync != 'function') {
            return naotJspiSuspend(new Promise(resolve => setTimeout(() => resolve(1), 0)));
        }
        const toResult = (result) => result == 'timed-out' ? 0 : 1;
        const wait = Atomics.waitAsync(new Int32Array(wasmMemory.buffer), address >>> 2, expectedValue,
            timeoutMilliseconds < 0 ? Infinity : timeoutMilliseconds);
        if (!wait.async) {
            return toResult(wait.value);
        }
        const result = naotJspiSuspend(wait.value.then(toResult));
#if ENVIRONMENT_MAY_BE_NODE
        if (ENVIRONMENT_IS_NODE) {
            // A pending "Atomics.waitAsync" doesn't keep NodeJS running, so the process could exit while Main waits.
            const keepAlive = setInterval(() => {}, 0x3FFFFFFF);
            result.finally(() => clearInterval(keepAlive));
        }
#endif
        return result;
    },
});
