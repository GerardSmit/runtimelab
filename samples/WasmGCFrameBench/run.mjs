// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { pathToFileURL } from "node:url";
import { WASI } from "node:wasi";

const [app, ...args] = process.argv.slice(2);
const mode = args[0]?.startsWith("--") ? args.shift() : "--low-latency";
const useWorker = mode === "--worker";
assert.ok(["--worker", "--batch", "--workstation", "--low-latency"].includes(mode));
if (!app || args.length > 4 || args.some(arg => !/^\d+$/.test(arg)))
    throw new Error("Usage: node run.mjs <benchmark.wasm> [--worker|--low-latency|--batch|--workstation] [actors frames warmup budgetUs]");

// Both runs use the same Preview 1 executable. Without --worker the
// collector must still make progress on the managed thread.
const url = pathToFileURL(app);
const wasi = new WASI({
    version: "preview1",
    args: [app, ...args],
    env: mode === "--workstation" ? { DOTNET_GCWasmMarkSweep: "0" } :
        { DOTNET_GCWasmMarkSweep: "1", DOTNET_GCLatencyMode: mode === "--batch" ? "0" : "2" },
    returnOnExit: true,
});
const { instance } = await WebAssembly.instantiate(await readFile(url), wasi.getImportObject());
let bridge;
if (useWorker) {
    const { startGCWorker } = await import(new URL("WasmGCWorker.mjs", url));
    const helper = await WebAssembly.compile(await readFile(new URL("WasmGCWorker.wasm", url)));
    bridge = await startGCWorker(instance.exports, helper);
}

try {
    const cpu = process.cpuUsage();
    assert.equal(wasi.start(instance), 0);
    const used = process.cpuUsage(cpu);
    console.log(`HOST linearBytes=${instance.exports.memory.buffer.byteLength} cpuMs=${(used.user + used.system) / 1000}`);
} finally {
    await bridge?.stop();
}

// Worker counters include warmup. A short run or small heap may never
// need the helper. Require activity for the default smoke workload.
if (bridge) {
    const { marks, sweeps } = bridge.stats();
    console.log(`WORKER marks=${marks} sweeps=${sweeps}`);
    if (args.length === 0)
        assert.ok(marks + sweeps > 0, "Default workload dispatched no GC jobs");
}
