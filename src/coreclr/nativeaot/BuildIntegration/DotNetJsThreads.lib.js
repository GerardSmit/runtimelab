// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// An Emscripten library which the build integration links into "dotnet.native.js" on a threaded browser
// build (WasmEnableThreads).
//
// The JS runtime of .NET lives on the main thread: the web workers which run the other threads only load
// the Emscripten code. The functions of the JS runtime which the runtime and the libraries call from any
// thread (random numbers, the completion of an asynchronous Main, the JS interop) therefore run on the
// main thread, like the system calls which Emscripten proxies there. The calling thread waits for them; the
// main thread runs them from its event loop, or while it waits for a lock or another thread itself.

addToLibrary({
    // The JS interop, see "JSMainThread.NativeAOT.cs" of System.Runtime.InteropServices.JavaScript.
    SystemInteropJS_BindJSImportST__proxy: "sync",
    SystemInteropJS_InvokeJSImportST__proxy: "sync",
    SystemInteropJS_ReleaseCSOwnedObject__proxy: "sync",
    SystemInteropJS_ResolveOrRejectPromise__proxy: "sync",
    SystemInteropJS_CancelPromise__proxy: "sync",
    SystemInteropJS_InvokeJSFunction__proxy: "sync",

    // The JS runtime.
    SystemJS_RandomBytes__proxy: "sync",
    SystemJS_GetLocaleInfo__proxy: "sync",
    SystemJS_MarkAsyncMain__proxy: "sync",
    SystemJS_ResolveMainPromise__proxy: "sync",
    SystemJS_RejectMainPromise__proxy: "sync",
    SystemJS_ConsoleClear__proxy: "sync",
    SystemJS_ScheduleTimer__proxy: "sync",
    SystemJS_ScheduleBackgroundJob__proxy: "sync",
    SystemJS_ScheduleFinalization__proxy: "sync",
    SystemJS_ScheduleDiagnosticServer__proxy: "sync",

    // dotnet.js hands its internals only to the module on the main thread; a worker has nothing to
    // initialize the JS runtime with.
    $DOTNET__postset: "if (!ENVIRONMENT_IS_PTHREAD) DOTNET.selfInitialize()",
    $BROWSER_UTILS__postset: "if (!ENVIRONMENT_IS_PTHREAD) BROWSER_UTILS.selfInitialize()",
    $DOTNET_INTEROP__postset: "if (!ENVIRONMENT_IS_PTHREAD) DOTNET_INTEROP.selfInitialize()",
    $BROWSER_HOST__postset: "if (!ENVIRONMENT_IS_PTHREAD) BROWSER_HOST.selfInitialize()",
});
