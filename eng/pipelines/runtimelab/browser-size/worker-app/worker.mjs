// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The JS side of the request handler: a Workers-style module whose "fetch" handler calls the exported
// .NET method. The runtime is created once, on the first request.
import { dotnet } from './dotnet.js'

let exportsPromise;

async function getExports() {
    const { getAssemblyExports, runMain } = await dotnet.withMainAssembly("WorkerApp").create();
    await runMain("WorkerApp", []);
    return (await getAssemblyExports("WorkerApp.dll")).WorkerApp.Program;
}

export default {
    async fetch(request) {
        exportsPromise ??= getExports();
        const program = await exportsPromise;
        return new Response(await program.HandleAsync(request.url));
    }
};
