// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import { dotnet, exit } from './dotnet.js'

const { runMain, setModuleImports, getAssemblyExports } = await dotnet
    .withMainAssembly("JsSmokeTest")
    .create();

setModuleImports('main.mjs', {
    interop: {
        add: (a, b) => a + b,
    }
});

let result = await runMain("JsSmokeTest", ["A", "B"]);

const exports = await getAssemblyExports("JsSmokeTest.dll");
const interop = exports.SmokeTest.Program.Interop;

if (interop.Greet("JS") !== "Hello, JS!") {
    result = 13;
}

if (await interop.SquareLater(7) !== 49) {
    result = 14;
}

// The interop only adds performance.measure entries when asked for (DOTNET_WASM_PERFORMANCE_MEASURE=1).
if (performance.getEntriesByType("measure").length !== 0) {
    result = 15;
}

console.log(result === 100 ? "PASSED" : `FAILED: ${result}`);
exit(result);
