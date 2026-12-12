// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The module the Worker starts from: the runtime starts in the global scope, while workerd evaluates this module, and
// the request handler runs once there so that its code is compiled before the first request (see dotnet.workers.js).
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, keepAliveForRuntimeJobs } from "./dotnet.workers.js";

const program = (await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "WorkersSmokeTest" })).WorkersSmokeTest.Program;
await program.HandleAsync("http://localhost/");

export default {
    async fetch(request, env, ctx) {
        const response = new Response(await program.HandleAsync(request.url));
        keepAliveForRuntimeJobs(ctx);
        return response;
    }
};
