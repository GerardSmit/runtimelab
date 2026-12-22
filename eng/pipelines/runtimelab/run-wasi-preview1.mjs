// Runs a WASI preview 1 module (WasiVersion=p1) in Node.js, whose WASI only implements preview 1: a module that
// imports anything else (a preview 2 interface, or a component instead of a core module) fails here.
// Usage: node run-wasi-preview1.mjs <module.wasm> [arguments...]
import { readFile } from "node:fs/promises";
import { argv, exit } from "node:process";
import { WASI } from "node:wasi";

const [modulePath, ...args] = argv.slice(2);
const wasi = new WASI({
    version: "preview1",
    args: [modulePath, ...args],
    // As in the runs in wasmtime, the application prints its exit code, which test-packages.ps1 reads.
    env: { DOTNET_WASI_PRINT_EXIT_CODE: "1" },
    returnOnExit: true,
});

const module = await WebAssembly.compile(await readFile(modulePath));
const instance = await WebAssembly.instantiate(module, wasi.getImportObject());
exit(wasi.start(instance));
