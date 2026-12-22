// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The module the Worker starts from, with the application on the server of the JS host. The ASP.NET Core host
// generates random values when it starts, which the global scope of a Worker may not, so the runtime starts in the
// first request (see dotnet.workers.js and dotnet.aspnetcore.js).
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";
import { createFetchHandler, serverAssembly } from "./dotnet.aspnetcore.js";

let handle;

export default {
    fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async keepUntil => {
        handle ??= createFetchHandler(await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "AspNetSsrSmokeTest", exportsAssemblyName: serverAssembly }));
        return handle(request, keepUntil);
    })
};
