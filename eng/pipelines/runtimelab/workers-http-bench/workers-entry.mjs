// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The module the Worker starts from: the runtime starts in the global scope, while Workers evaluate this module, and
// each route runs once there so that its code is compiled before the first request (see dotnet.workers.js).
import { dotnet } from "./dotnet.js";
import * as nativeModule from "./dotnet.native.js";
import * as runtimeModule from "./dotnet.runtime.js";
import wasmModule from "./dotnet.native.wasm";
import { startDotnetOnWorkers, runWithRuntimeJobs } from "./dotnet.workers.js";
import { computeBody } from "./payload.mjs";

const exports = await startDotnetOnWorkers({ dotnet, nativeModule, runtimeModule, wasmModule, mainAssemblyName: "HttpBench" });
const handle = exports.HttpBench.Program.Handle;
handle("GET", "/plaintext", "");
handle("GET", "/json", "");
handle("POST", "/compute", computeBody());

export default {
    fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async () => {
        const path = new URL(request.url).pathname;
        const body = request.method === "POST" ? await request.text() : "";
        const text = handle(request.method, path, body);
        if (text === "") return new Response("Not found", { status: 404 });
        return new Response(text, { headers: { "content-type": path === "/plaintext" ? "text/plain" : "application/json" } });
    })
};
