// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The module the Worker starts from, for an application that starts the runtime in its first request rather than in
// the global scope (see dotnet.workers.js).
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, keepAliveForRuntimeJobs } from "./dotnet.workers.js";

let program;

export default {
    async fetch(request, env, ctx) {
        program ??= (await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "WorkersSmokeTest" })).WorkersSmokeTest.Program;
        const response = new Response(await program.HandleAsync(request.url));
        keepAliveForRuntimeJobs(ctx);
        return response;
    }
};
