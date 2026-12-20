// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs in NodeJS ("node main.mjs") and in a browser ("index.html", see "run-in-browser.mjs").

import { dotnet, exit } from './dotnet.js'

const { runMain, setModuleImports, getAssemblyExports } = await dotnet
    .withMainAssembly("JsSmoke-Test")
    .create();

setModuleImports('main.mjs', {
    interop: {
        add: (a, b) => a + b,
    }
});

let result = await runMain("JsSmoke-Test", ["A", "B"]);

const exports = await getAssemblyExports("JsSmoke-Test.dll");
const interop = exports.SmokeTest.Program.Interop;

if (interop.Greet("JS") !== "Hello, JS!") {
    result = 13;
}

if (await interop.SquareLater(7) !== 49) {
    result = 14;
}

// The finalizers of objects that are no longer used run, called back by the JS event loop.
if (await interop.FinalizedObjects() !== 10) {
    console.log("The finalizers did not run");
    result = 19;
}

// The interop only adds performance.measure entries when asked for (DOTNET_WASM_PERFORMANCE_MEASURE=1).
if (performance.getEntriesByType("measure").length !== 0) {
    result = 15;
}

// Found by the names of their WASM exports, which the generator and the JS runtime compute in the same way.
const names = exports.SmokeTest.Names["Ünïcode"];
if (names["Ĥéllo"]() !== "accent" || names["Привет"]() !== "cyrillic" || names["你好"]() !== "cjk") {
    console.log("Unexpected results from the exports with non-ASCII names");
    result = 16;
}

const collideValues = [exports.SmokeTest.Collide.B_C.Value(), exports.SmokeTest.Collide.B.C.Value()];
if (collideValues[0] !== 1 || collideValues[1] !== 2) {
    console.log(`Unexpected results from the exports with colliding names: ${JSON.stringify(collideValues)}`);
    result = 17;
}

// A dependency built with the JSExport generator of the SDK, whose exports are bound with reflection.
const library = await getAssemblyExports("JsSmokeTest.Library.dll");
if (library.SmokeTest.Library.LibraryExports.Describe(5) !== "library 5") {
    console.log("Unexpected result from the export of the library");
    result = 18;
}

console.log(result === 100 ? "PASSED" : `FAILED: ${result}`);
exit(result);
