// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// An Emscripten library which the build integration links into "dotnet.native.js" on a threaded browser
// build (WasmEnableThreads).
//
// The JS runtime of .NET lives on the main thread. The functions of the JS runtime which the runtime calls from any
// thread (random numbers, the completion of an asynchronous Main, the timers) therefore run on the main thread, like
// the system calls which Emscripten proxies there. The calling thread waits for them; the main thread runs them from
// its event loop, or while it waits for a lock or another thread itself. None of them calls back into managed code.
//
// The JS interop runs on the thread which owns the JS objects, like on the other runtimes with
// FEATURE_WASM_MANAGED_THREADS: the main thread, or the thread of a JSWebWorker, which has a JS realm of its own (its
// web worker). Managed code sends the calls of other threads there ("JSThreads.NativeAOT.cs" of
// System.Runtime.InteropServices.JavaScript), and the target thread runs them from its event loop. Every web worker
// therefore loads the interop part of the JS runtime ("dotnet.runtime.js") when it loads, see DOTNET_THREADS.

addToLibrary({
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

    // dotnet.js hands its internals only to the module on the main thread; a worker initializes the parts of the JS
    // runtime which the JS interop needs itself, see DOTNET_THREADS.
    $DOTNET__postset: "if (!ENVIRONMENT_IS_PTHREAD) DOTNET.selfInitialize()",
    $BROWSER_UTILS__postset: "if (!ENVIRONMENT_IS_PTHREAD) BROWSER_UTILS.selfInitialize()",
    $DOTNET_INTEROP__postset: "if (!ENVIRONMENT_IS_PTHREAD) DOTNET_INTEROP.selfInitialize()",
    $BROWSER_HOST__postset: "if (!ENVIRONMENT_IS_PTHREAD) BROWSER_HOST.selfInitialize()",

    // The natives of "Interop.Runtime.NativeAOT.cs" for FEATURE_WASM_MANAGED_THREADS. They run on the thread which owns
    // the JS realm.
    SystemInteropJS_InvokeJSImportMT__deps: ["$dotnetRuntimeExports"],
    SystemInteropJS_InvokeJSImportMT: (signature, args) => dotnetRuntimeExports.invokeJSImportMT(signature, args),

    // Returns 0 when this realm has no JS interop: the worker didn't load the JS runtime.
    SystemInteropJS_InstallWebWorkerInterop__deps: ["$DOTNET_THREADS", "$dotnetRuntimeExports", "$runtimeKeepalivePush"],
    SystemInteropJS_InstallWebWorkerInterop: (proxyGCHandle, pumpHandler) => {
        if (ENVIRONMENT_IS_PTHREAD && !DOTNET_THREADS.isWorkerInteropReady) {
            return 0;
        }
        dotnetRuntimeExports.installWebWorkerInterop(proxyGCHandle);
        DOTNET_THREADS.pumpHandler = pumpHandler;
        if (ENVIRONMENT_IS_PTHREAD) {
            // The worker keeps running its event loop for the thread after its entry point returns (an "external
            // event loop"), until the interop is uninstalled.
            runtimeKeepalivePush();
        }
        return 1;
    },

    SystemInteropJS_UninstallWebWorkerInterop__deps: ["$DOTNET_THREADS", "$dotnetRuntimeExports", "$runtimeKeepalivePop"],
    SystemInteropJS_UninstallWebWorkerInterop: () => {
        DOTNET_THREADS.cancelPump();
        DOTNET_THREADS.pumpHandler = 0;
        dotnetRuntimeExports.uninstallWebWorkerInterop();
        if (ENVIRONMENT_IS_PTHREAD) {
            // The thread exits once the current callback returns to the event loop.
            runtimeKeepalivePop();
        }
    },

    // Pumps the JSSynchronizationContext of this thread on the next turn of its event loop.
    SystemInteropJS_ScheduleSynchronizationContext__deps: ["$DOTNET_THREADS", "$safeSetTimeout", "$getWasmTableEntry"],
    SystemInteropJS_ScheduleSynchronizationContext: () => {
        if (DOTNET_THREADS.pumpTimer !== undefined || !DOTNET_THREADS.pumpHandler) {
            return;
        }
        DOTNET_THREADS.pumpTimer = safeSetTimeout(() => {
            DOTNET_THREADS.pumpTimer = undefined;
            const pumpHandler = DOTNET_THREADS.pumpHandler;
            if (pumpHandler) {
                getWasmTableEntry(pumpHandler)();
            }
        }, 0);
    },

    $DOTNET_THREADS__postset: "DOTNET_THREADS.init();",
    // The JS interop of the main thread installs itself at startup (JSSynchronizationContext.InstallWebWorkerInterop),
    // so every threaded build with the JS runtime links this.
    $DOTNET_THREADS__deps: ["$PThread", "$DOTNET", "$BROWSER_UTILS", "$DOTNET_INTEROP", "$runtimeKeepalivePop", "abort"],
    $DOTNET_THREADS: {
        isWorkerInteropReady: false,
        pumpHandler: 0,
        pumpTimer: undefined,

        init() {
            if (ENVIRONMENT_IS_PTHREAD) {
                DOTNET_THREADS.initWorker();
            } else {
                DOTNET_THREADS.initMainThread();
            }
        },

        cancelPump() {
            if (DOTNET_THREADS.pumpTimer !== undefined) {
                clearTimeout(DOTNET_THREADS.pumpTimer);
                // "safeSetTimeout" keeps the runtime alive until the timer runs
                runtimeKeepalivePop();
                DOTNET_THREADS.pumpTimer = undefined;
            }
        },

        // Tells each web worker where the JS runtime is, before Emscripten loads the module there.
        initMainThread() {
            const loadWasmModuleToWorker = PThread.loadWasmModuleToWorker;
            PThread.loadWasmModuleToWorker = (worker) => {
                const config = typeof dotnetInternals == "object" ? dotnetInternals?.[2] : undefined;
                const runtimeUrl = config?.resources?.jsModuleRuntime?.[0]?.resolvedUrl;
                if (runtimeUrl) {
                    // Without a "cmd", Emscripten's handler of the worker ignores the message.
                    worker.postMessage({ dotnetRuntimeUrl: runtimeUrl });
                }
                return loadWasmModuleToWorker(worker);
            };
        },

        // Imports the JS runtime before Emscripten loads the module, so that the worker has JS interop by the time a
        // thread starts there. A worker which can't import it runs threads without JS interop of their own.
        initWorker() {
            const handleMessage = self.onmessage;
            let runtimeModule;
            // Emscripten replaces the handler when it loads the module.
            const handleMessageWithInterop = (e) => {
                handleMessage(e);
                if (runtimeModule && e.data?.cmd == {{{ CMD_LOAD }}}) {
                    DOTNET_THREADS.initWorkerInterop(runtimeModule);
                }
            };
            self.onmessage = (e) => {
                const runtimeUrl = e.data?.dotnetRuntimeUrl;
                if (runtimeUrl === undefined) {
                    handleMessage(e);
                    return;
                }
                // The messages wait for the import, which can end before or after the main thread sends the module.
                const pending = [];
                self.onmessage = (e) => pending.push(e);
                DOTNET_THREADS.importRuntime(runtimeUrl)
                    .then((module) => runtimeModule = module, (error) => err(`Failed to load the JS runtime of .NET on a web worker from ${runtimeUrl}: ${error}`))
                    .finally(() => {
                        self.onmessage = handleMessageWithInterop;
                        for (const message of pending) {
                            self.onmessage(message);
                        }
                    });
            };
        },

        importRuntime(runtimeUrl) {
#if ENVIRONMENT_MAY_BE_NODE
            // NodeJS imports a path as a file URL.
            if (ENVIRONMENT_IS_NODE && !/^[a-z][a-z0-9+.-]+:/i.test(runtimeUrl)) {
                runtimeUrl = require("node:url").pathToFileURL(runtimeUrl).href;
            }
#endif
            return import(/* webpackIgnore: true */ runtimeUrl);
        },

        // Gives the modules of the JS runtime what the loader ("dotnet.js") gives them on the main thread, as far as the
        // JS interop uses it. Keep the table in sync with "loaderExportsToTable" of the loader.
        initWorkerInterop(runtimeModule) {
            try {
                const config = {};
                const promiseControlSymbol = Symbol.for("wasm promise control");
                const createPromiseCompletionSource = () => {
                    let control;
                    const promise = new Promise((resolve, reject) => {
                        control = {
                            isDone: false,
                            promise: null,
                            resolve: (data) => { if (!control.isDone) { control.isDone = true; resolve(data); } },
                            reject: (reason) => { if (!control.isDone) { control.isDone = true; reject(reason); } },
                            propagateFrom: (other) => other.then(control.resolve).catch(control.reject),
                        };
                    });
                    control.promise = promise;
                    promise[promiseControlSymbol] = control;
                    return control;
                };
                const normalizeException = (reason) => {
                    const message = reason?.message ?? (reason === undefined ? "unknown exception" : String(reason));
                    const stack = typeof reason == "object" ? reason?.stack : undefined;
                    return stack ? (stack.startsWith(message) ? stack : message + "\n" + stack) : message;
                };
                const notOnWorker = (name) => () => { throw new Error(`${name} is not available on a web worker.`); };
                const loaderExportsTable = [
                    () => {}, // debug
                    (message, ...data) => console.info(message, ...data),
                    (message, ...data) => console.warn(message, ...data),
                    (message, ...data) => console.error(message, ...data),
                    (condition, message) => { if (!condition) throw new Error(`Assert failed: ${message}`); },
                    (condition, messageFactory) => { if (!condition) throw new Error(`Assert failed: ${messageFactory()}`); },
                    notOnWorker("resolveRunMainPromise"),
                    notOnWorker("rejectRunMainPromise"),
                    notOnWorker("getRunMainPromise"),
                    createPromiseCompletionSource,
                    (promise) => promise[promiseControlSymbol] !== undefined,
                    (promise) => promise[promiseControlSymbol],
                    () => ABORT, // isExited
                    () => !ABORT, // isRuntimeRunning
                    () => {}, // addOnExitListener
                    notOnWorker("abortStartup"),
                    (exitCode, reason) => abort(reason ?? exitCode), // quitNow
                    (exitCode, reason) => abort(reason ?? exitCode), // exit
                    normalizeException,
                    notOnWorker("fetchSatelliteAssemblies"),
                    notOnWorker("fetchLazyAssembly"),
                ];
                const api = {
                    INTERNAL: {},
                    Module,
                    runtimeId: undefined,
                    // An empty git hash skips the checks which compare the modules with the loader.
                    runtimeBuildInfo: { productVersion: "", gitHash: "", buildConfiguration: "", wasmEnableThreads: true, wasmEnableSIMD: true, wasmEnableExceptionHandling: true },
                    getConfig: () => config,
                    exit: (exitCode, reason) => abort(reason ?? exitCode),
                    invokeLibraryInitializers: () => {},
                };
                const internals = [api, [], config, loaderExportsTable, undefined, undefined, undefined, undefined, undefined, undefined];
                // the variable of the module which the libraries initialize from, see "libSystem.Native.Browser.extpost.js"
                dotnetInternals = internals;
                DOTNET.selfInitialize();
                BROWSER_UTILS.selfInitialize();
                DOTNET_INTEROP.selfInitialize();
                runtimeModule.dotnetInitializeModule(internals);
                DOTNET_THREADS.isWorkerInteropReady = true;
            } catch (error) {
                err(`Failed to initialize the JS interop of .NET on a web worker: ${error}`);
            }
        },
    },
});
