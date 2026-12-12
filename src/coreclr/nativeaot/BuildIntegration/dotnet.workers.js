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
//   import { startDotnetOnWorkers, keepAliveForRuntimeJobs } from "./dotnet.workers.js";
//   const exports = await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "MyApp" });
//   export default {
//       async fetch(request, env, ctx) {
//           const response = new Response(await exports.MyApp.Handler.HandleAsync(request.url));
//           keepAliveForRuntimeJobs(ctx);
//           return response;
//       }
//   };
// To start in the first request instead, keep the exports in a variable that the handler sets:
//   exports ??= await startDotnetOnWorkers(...);

// Starts the runtime, runs Main and returns the JS exports of the main assembly. Call it in the global scope or from a
// request handler, and keep the result rather than the promise: a later request cannot wait for a promise of the first.
export async function startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName, args = [] }) {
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
            .withResourceLoader((type, name, defaultUri) => name.endsWith(".wasm")
                ? { ok: true, arrayBuffer: async () => new ArrayBuffer(0) }
                : defaultUri)
            .create();
        Object.assign(WebAssembly, { Module, validate, compile });
        await runMain(mainAssemblyName, args);
        return await getAssemblyExports(`${mainAssemblyName}.dll`);
    } finally {
        Object.assign(WebAssembly, { Module, validate, compile });
    }
}

// Keeps the request alive until the runtime's jobs that are due right away (thread pool work items, continuations,
// timers due now) have run; otherwise Workers cancel their timers when the request ends and the runtime stalls.
export function keepAliveForRuntimeJobs(ctx) {
    ctx.waitUntil((async () => {
        for (let i = 0; i < 3; i++) {
            await new Promise(resolve => setTimeout(resolve, 0));
        }
    })());
}
