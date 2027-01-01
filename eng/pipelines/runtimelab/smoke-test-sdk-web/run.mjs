// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the published web app on its host and requests a page: node run.mjs <publish directory> <runtime identifier> [<expected text>] [<path>].
// WASMTIME names another wasmtime than the one of the path.
import { spawn } from "node:child_process";
import { createServer } from "node:http";
import { join, resolve } from "node:path";
import { pathToFileURL } from "node:url";

const directory = resolve(process.argv[2]);
const rid = process.argv[3];
const expected = process.argv[4] ?? "Hello from ASP.NET Core";
const path = process.argv[5] ?? "/";
// The settings of the templates turn off the log lines of ASP.NET Core for each request, which tell whether the logger works.
const logLevel = ["Logging__LogLevel__Microsoft.AspNetCore", "Information"];

let base;
let child;
if (rid === "browser-wasm") {
    const { dotnet } = await import(pathToFileURL(join(directory, "dotnet.js")));
    const { createNodeRequestListener, serverAssembly } = await import(pathToFileURL(join(directory, "dotnet.aspnetcore.js")));
    const { runMain, getAssemblyExports } = await dotnet.withMainAssembly("SdkWebSmokeTest").create();
    await runMain("SdkWebSmokeTest", []);
    const server = createServer(createNodeRequestListener(await getAssemblyExports(serverAssembly)));
    await new Promise(done => server.listen(0, "127.0.0.1", done));
    base = `http://127.0.0.1:${server.address().port}`;
} else {
    // A free port. Kestrel does not say which one it chose without a logger.
    const probe = createServer();
    await new Promise(done => probe.listen(0, "127.0.0.1", done));
    const port = probe.address().port;
    await new Promise(done => probe.close(done));
    base = `http://127.0.0.1:${port}`;
    child = rid === "wasi-wasm"
        ? spawn(process.env.WASMTIME || "wasmtime", ["serve", "-S", "cli", "-O", "pooling-allocator=n", "--env", logLevel.join("="), "--dir", `${directory}::/`, "--addr", `127.0.0.1:${port}`,
            join(directory, "SdkWebSmokeTest.wasm")], { stdio: "inherit" })
        : spawn(join(directory, `SdkWebSmokeTest${process.platform === "win32" ? ".exe" : ""}`), ["--urls", base],
            { stdio: "inherit", env: { ...process.env, [logLevel[0]]: logLevel[1] } });
    child.on("error", error => { console.log(`${error}`); process.exit(1); });
}

let text = "";
for (let attempt = 0; attempt < 60 && !text; attempt++) {
    try {
        const response = await fetch(base + path, { signal: AbortSignal.timeout(30000) });
        text = `${response.status} ${await response.text()}`;
    } catch {
        await new Promise(done => setTimeout(done, 500));
    }
}
console.log(text);
child?.kill();
const ok = text === `200 ${expected}`;
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
