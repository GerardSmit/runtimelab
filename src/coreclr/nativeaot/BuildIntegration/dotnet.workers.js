// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the .NET runtime of an application on Cloudflare Workers (workerd), published with "WasmCloudflareWorkers".
// Workers differ from a browser in ways the loader ("dotnet.js") does not expect:
// - WebAssembly is only instantiated from modules the platform compiled ahead of time (a ".wasm" module import), so
//   the loader gets the imported module instead of fetching and compiling "dotnet.native.wasm", and its checks of the
//   engine's features, which compile small modules from bytes, are let through.
// - The JS modules of the runtime are bundled with the Worker, so they are imported statically and given to the loader.
// - The global scope may not set timers or generate random values, so the runtime starts in the first request.
// - A promise settles only in the request that created it, and the timers of a request are cancelled when it ends.
//   The runtime runs its thread pool work items and timers from timers, so each request has to stay alive until the
//   jobs that are due right away have run ("keepAliveForRuntimeJobs").
// - The runtime has one timer for all .NET timers (Task.Delay, the thread pool), and replaces it whenever the next due
//   time changes, whichever request that is in. With concurrent requests, the timer a request waits for can belong to a
//   request that has ended (or that replaced it), so the request waits for a timer that never fires and Workers cancel it
//   as hung. The timers of the runtime are therefore shared: "runWithRuntimeJobs" gives each request its own timers for
//   them, and the first to fire runs the job.
//
// Usage, in the module the Worker starts from:
//   import { dotnet } from "./dotnet.js";
//   import * as nativeModule from "./dotnet.native.js";
//   import * as runtimeModule from "./dotnet.runtime.js";
//   import wasmModule from "./dotnet.native.wasm";
//   import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";
//   let exports;
//   export default {
//       fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async () => {
//           exports ??= await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "MyApp" });
//           return new Response(await exports.MyApp.Handler.HandleAsync(request.url));
//       })
//   };

// Starts the runtime, runs Main and returns the JS exports of the main assembly. Call it from a request handler, and
// keep the result rather than the promise: a later request cannot wait for a promise of the first one.
export async function startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName, args = [] }) {
    shareTimers();
    const { Module, validate, instantiate } = WebAssembly;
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
    const instantiateApplication = async (_, imports) => ({ module: wasmModule, instance: await instantiate(wasmModule, imports) });
    const { instantiateStreaming, compile } = WebAssembly;
    WebAssembly.instantiateStreaming = instantiateApplication;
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
            // The bytes of the module are not used: an empty response stands in for them.
            .withResourceLoader((type, name, defaultUri) => name.endsWith(".wasm")
                ? new Response(new Uint8Array(0), { headers: { "Content-Type": "application/wasm" } })
                : defaultUri)
            .create();
        Object.assign(WebAssembly, { Module, validate, instantiateStreaming, compile });
        await runMain(mainAssemblyName, args);
        return await getAssemblyExports(`${mainAssemblyName}.dll`);
    } finally {
        Object.assign(WebAssembly, { Module, validate, instantiateStreaming, compile });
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
export async function runWithRuntimeJobs(ctx, work) {
    shareTimers();
    const pump = new RequestTimers();
    requests.add(pump);
    try {
        return await work();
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
        const timer = { callback, args, delay, fired: false };
        // The id is the id of the timer of the request that set it.
        timer.id = setTimer.call(globalThis, () => fire(timer), delay);
        sharedTimers.set(timer.id, timer);
        for (const request of requests) request.wake();
        return timer.id;
    };

    globalThis.clearTimeout = function (id) {
        const timer = sharedTimers.get(id);
        if (timer === undefined) return clearTimer.call(globalThis, id);
        // The timers that other requests set for it do nothing once it has fired or has been cancelled.
        sharedTimers.delete(id);
        timer.fired = true;
        try {
            clearTimer.call(globalThis, id);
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
                    this.#timers.set(timer, setTimer.call(globalThis, () => fire(timer), timer.delay));
                }
            }
            await new Promise(resolve => this.#resolve = resolve);
        }
    }
}
