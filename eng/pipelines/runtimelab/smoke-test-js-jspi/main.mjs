// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Node before version 25 has JSPI behind a flag: run again with it.
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

if (typeof WebAssembly.Suspending !== "function") {
    const { status } = spawnSync(process.execPath, ["--experimental-wasm-jspi", fileURLToPath(import.meta.url)], { stdio: "inherit" });
    process.exit(status ?? 1);
}

const { dotnet, exit } = await import('./dotnet.js');

const { runMain, setModuleImports, getAssemblyExports } = await dotnet
    .withMainAssembly("JsSmokeTestJspi")
    .create();

setModuleImports('main.mjs', {
    interop: {
        add: (a, b) => a + b,
    }
});

// Main blocks (Task.Wait) while the event loop runs, so the entry point is a promise.
let result = await runMain("JsSmokeTestJspi", []);

const exports = await getAssemblyExports("JsSmokeTestJspi.dll");
const interop = exports.SmokeTest.Program.Interop;

if (interop.Greet("JS") !== "Hello, JS!") {
    result = 13;
}

if (await interop.SquareLater(7) !== 49) {
    result = 14;
}

// A blocking wait in a JSExport can't suspend: it throws, which JS sees as an exception.
if (!interop.BlockingWaitThrows()) {
    result = 15;
}

console.log(result === 100 ? "PASSED" : `FAILED: ${result}`);
exit(result);
