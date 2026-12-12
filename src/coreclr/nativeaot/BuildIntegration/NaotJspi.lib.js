// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Linked with "WasmEnableJspi": the import a blocking wait of the single-threaded browser runtime calls to give a turn
// of the event loop (see WasmJspi.Browser.cs). It is asynchronous, so with JSPI the engine suspends the WebAssembly
// stack until the returned promise settles, and the event loop runs the timers, thread pool work items and promise
// callbacks of the runtime in the meantime.
addToLibrary({
    NaotJspi_YieldToEventLoop__async: true,
    NaotJspi_YieldToEventLoop: () => new Promise(resolve => setTimeout(resolve, 0)),
});
