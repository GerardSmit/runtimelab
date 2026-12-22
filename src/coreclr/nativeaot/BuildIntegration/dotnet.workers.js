// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the .NET runtime of an application on Cloudflare Workers (workerd), published with "WasmCloudflareWorkers".
// Workers differ from a browser in ways the loader ("dotnet.js") does not expect:
// - WebAssembly is only instantiated from modules the platform compiled ahead of time (a ".wasm" module import), so
//   the loader gets the imported module instead of fetching and compiling "dotnet.native.wasm", and its checks of the
//   engine's features, which compile small modules from bytes, are let through.
// - The JS modules of the runtime are bundled with the Worker, so they are imported statically and given to the loader.
// - A promise settles only in the request that created it, and the timers of a request are cancelled when it ends.
//   The runtime runs its thread pool work items and timers from timers, so each request has to stay alive until the
//   jobs that are due right away have run ("keepAliveForRuntimeJobs").
// - The runtime has one timer for all .NET timers (Task.Delay, the thread pool), and replaces it whenever the next due
//   time changes, whichever request that is in. With concurrent requests, the timer a request waits for can belong to a
//   request that has ended (or that replaced it), so the request waits for a timer that never fires and Workers cancel it
//   as hung. The timers of the runtime are therefore shared: "runWithRuntimeJobs" gives each request its own timers for
//   them, and the first to fire runs the job. A timer that is due when no request is in progress runs at the start of the
//   next request; Workers run no code between requests, so work that must run then needs "ctx.waitUntil" or a Durable
//   Object alarm.
//
// The runtime can start in the global scope, while Workers evaluate the module (a top-level await), or in the first
// request. In the global scope, the CPU time of the start counts towards the Worker's startup and not towards the first
// request of each new isolate; calling the request handler once there also compiles its code before the first request.
// The global scope may not do I/O, set timers or generate cryptographically secure random values, so Main and the
// code called there must not await I/O or timers; otherwise start the runtime in the first request.
//
// Usage, in the module the Worker starts from:
//   import { dotnet } from "./dotnet.js";
//   import * as nativeModule from "./dotnet.native.js";
//   import * as runtimeModule from "./dotnet.runtime.js";
//   import wasmModule from "./dotnet.native.wasm";
//   import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";
//   const exports = await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "MyApp" });
//   export default {
//       fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async () =>
//           new Response(await exports.MyApp.Handler.HandleAsync(request.url)))
//   };
// To start in the first request instead, keep the exports in a variable that the handler sets:
//   exports ??= await startDotnetOnWorkers(...);

// Starts the runtime, runs Main and returns the JS exports of the main assembly, or of "exportsAssemblyName". Call it in the global scope or from a
// request handler, and keep the result rather than the promise: a later request cannot wait for a promise of the first.
// NAOT-LLVM: The loader starts one runtime per isolate. A second call in the same isolate (a Durable Object that is created
// again after it was evicted lands in the isolate of the first one) returns the exports of the first start.
let started;

export async function startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName, exportsAssemblyName = `${mainAssemblyName}.dll`, args = [] }) {
    if (started) return started;
    shareTimers();
    const { Module, validate, compile } = WebAssembly;
    WebAssembly.validate = () => true;
    WebAssembly.Module = function (bytes) {
        try {
            return new Module(bytes);
        } catch {
            // Workers refuse to compile bytes; the platform compiled the application's module with every feature it uses.
            return wasmModule;
        }
    };
    WebAssembly.Module.prototype = Module.prototype;
    WebAssembly.compile = async () => wasmModule;

    try {
        const { getAssemblyExports, runMain } = await dotnet
            .withMainAssembly(mainAssemblyName)
            .withModuleConfig({
                onConfigLoaded(config) {
                    for (const asset of config.resources.jsModuleNative ?? []) asset.moduleExports = nativeModule;
                    for (const asset of config.resources.jsModuleRuntime ?? []) asset.moduleExports = runtimeModule;
                },
            })
            // The bytes of the module are not used: an empty response stands in for them. It is not a Response, which
            // the global scope may not create; the loader then reads its bytes, and compiling them gives the module.
            // The ICU data files of an application with culture data are "Data" modules of the Worker, which give
            // their bytes; a Worker cannot fetch its own files.
            .withResourceLoader((type, name, defaultUri) => {
                if (type === "dotnetwasm") return { ok: true, arrayBuffer: async () => new ArrayBuffer(0) };
                if (type === "globalization") return import(`./${name}`).then(data => ({ ok: true, arrayBuffer: async () => data.default }));
                return defaultUri;
            })
            .create();
        Object.assign(WebAssembly, { Module, validate, compile });
        await runMain(mainAssemblyName, args);
        return started = await getAssemblyExports(exportsAssemblyName);
    } finally {
        Object.assign(WebAssembly, { Module, validate, compile });
    }
}

// Keeps the request alive until the runtime's jobs that are due right away (thread pool work items, continuations,
// timers due now) have run; otherwise Workers cancel their timers when the request ends and the runtime stalls.
// "runWithRuntimeJobs" does this too.
export function keepAliveForRuntimeJobs(ctx) {
    ctx.waitUntil((async () => {
        for (let i = 0; i < 3; i++) {
            await new Promise(resolve => setTimeout(resolve, 0));
        }
    })());
}

// Runs the work of a request (it returns the response) so that every timer of the runtime that is pending while the
// request is in progress also has a timer in this request. The first of them to fire runs the job, in whichever
// request that is, so a job waits for no request but any request that is still in progress. Without this, a request
// that awaits a .NET timer (Task.Delay, a timeout) is cancelled as hung when the timer was set from a request that has
// ended. When the work is done, the request stays alive until the jobs due right away have run (see above).
// The work is given "keepUntil": for work that goes on after it has returned the response, such as a body that the
// runtime streams, the request keeps its timers for the runtime until the promise given to keepUntil settles.
export async function runWithRuntimeJobs(ctx, work) {
    shareTimers();
    const pump = new RequestTimers();
    requests.add(pump);
    try {
        return await work(promise => ctx.waitUntil(runWithRuntimeJobs(ctx, () => promise)));
    } finally {
        requests.delete(pump);
        pump.stop();
        keepAliveForRuntimeJobs(ctx);
    }
}

// The timers that are pending, by the id of the timer that was set where they were created, and the requests in
// progress ("runWithRuntimeJobs").
const sharedTimers = new Map();
const requests = new Set();
let timersShared = false;
let setTimer, clearTimer;

// Replaces "setTimeout" and "clearTimeout", which the loader and the runtime use for all their timers, with versions
// that keep a timer in the request that sets it as before, and also record it for the requests in progress.
function shareTimers() {
    if (timersShared) return;
    timersShared = true;
    ({ setTimeout: setTimer, clearTimeout: clearTimer } = globalThis);

    globalThis.setTimeout = function (callback, delay, ...args) {
        if (typeof callback !== "function") return setTimer.call(globalThis, callback, delay, ...args);
        const timer = { callback, args, due: Date.now() + (Number(delay) || 0), fired: false };
        // The id is the id of the timer of the request that set it. With the Node.js timers of newer compatibility dates,
        // setTimeout returns a Timeout object, which converts to its numeric id; the runtime keeps the number.
        timer.handle = setTimer.call(globalThis, () => fire(timer), delay);
        timer.id = Number(timer.handle);
        sharedTimers.set(timer.id, timer);
        for (const request of requests) request.wake();
        return timer.id;
    };

    globalThis.clearTimeout = function (id) {
        const timer = id === undefined || id === null ? undefined : sharedTimers.get(Number(id));
        if (timer === undefined) return clearTimer.call(globalThis, id);
        // The timers that other requests set for it do nothing once it has fired or has been cancelled.
        sharedTimers.delete(timer.id);
        timer.fired = true;
        try {
            clearTimer.call(globalThis, timer.handle);
        } catch {
            // The timer belongs to another request.
        }
        for (const request of requests) request.wake();
    };
}

function fire(timer) {
    if (timer.fired) return;
    timer.fired = true;
    sharedTimers.delete(timer.id);
    timer.callback(...timer.args);
}

// The timers of one request for the pending timers of the runtime. They are set from a task of the request, which is why
// they are set after waiting for a promise that the other requests resolve: a timer belongs to the request it is set in.
class RequestTimers {
    #timers = new Map();
    #stopped = false;
    #resolve = undefined;

    constructor() {
        this.#run();
    }

    wake() {
        this.#resolve?.();
        this.#resolve = undefined;
    }

    stop() {
        this.#stopped = true;
        this.wake();
        for (const id of this.#timers.values()) clearTimer.call(globalThis, id);
        this.#timers.clear();
    }

    async #run() {
        while (!this.#stopped) {
            for (const [timer, id] of this.#timers) {
                if (timer.fired) {
                    clearTimer.call(globalThis, id);
                    this.#timers.delete(timer);
                }
            }
            for (const timer of sharedTimers.values()) {
                if (!this.#timers.has(timer)) {
                    // The time that is left; a timer that became due between requests runs at the start of the next one.
                    this.#timers.set(timer, setTimer.call(globalThis, () => fire(timer), Math.max(0, timer.due - Date.now())));
                }
            }
            await new Promise(resolve => this.#resolve = resolve);
        }
    }
}
