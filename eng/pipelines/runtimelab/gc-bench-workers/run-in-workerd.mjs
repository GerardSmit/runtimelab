// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the published workload in workerd, the runtime of Cloudflare Workers ("npm install workerd"), in one isolate:
// the time workerd takes to load the Worker (which includes compiling the module), the first request (which starts
// the .NET runtime), and then many "/api" requests. Prints a "MEMORY" line with the linear memory every 1000 requests,
// and a "RESULT" line at the end, for run-gc-bench.ps1.
// Usage: node run-in-workerd.mjs [requests] [path to workerd]; "WORKERD" can name workerd too. With "GCBENCH_URL" set,
// it sends the requests to a Worker deployed there instead (load_ms is then 0). On Cloudflare the clock only advances
// on I/O, so the handler times are 0 there; take the CPU time from "wrangler tail".

import { spawn, spawnSync } from "node:child_process";
import { connect } from "node:net";
import { fileURLToPath } from "node:url";

const requests = Number(process.argv[2] ?? 10000);
const workerd = process.argv[3] ?? process.env.WORKERD ?? "workerd";
const root = fileURLToPath(new URL(".", import.meta.url));
const port = 8788;
const remote = process.env.GCBENCH_URL;

const listening = () => new Promise(resolve => {
    const socket = connect(port, "127.0.0.1", () => { socket.destroy(); resolve(true); });
    socket.on("error", () => resolve(false));
});
// A workerd left over from another run would serve its own isolate.
if (!remote && await listening()) {
    console.log(`FAILED: port ${port} is already in use`);
    process.exit(1);
}

const started = performance.now();
// The npm wrapper (workerd.cmd) needs a shell, and it sometimes ends during a long run; prefer the binary itself.
const shell = process.platform === "win32" && !workerd.toLowerCase().endsWith(".exe");
const child = remote ? null : spawn(workerd, ["serve", "workerd.capnp"], { cwd: root, shell, stdio: ["ignore", "pipe", "pipe"] });
let log = "";
child?.stdout.on("data", data => log += data);
child?.stderr.on("data", data => log += data);

// On Windows workerd may run under a shell, so end the whole process tree.
function stop() {
    if (!child) return;
    if (process.platform === "win32") spawnSync("taskkill", ["/pid", String(child.pid), "/t", "/f"], { stdio: "ignore" });
    else child.kill();
}

function fail(message) {
    console.log(log);
    console.log(`FAILED: ${message}`);
    stop();
    process.exit(1);
}

const url = remote ?? `http://127.0.0.1:${port}`;
let sent = 0, retries = 0;
async function request(path) {
    sent++;
    const start = performance.now();
    let response, text;
    // Connections to workerd on Windows are sometimes reset; retry those a few times.
    for (let attempt = 0; ; attempt++) {
        try {
            response = await fetch(url + path);
            text = await response.text();
            break;
        } catch (e) {
            if (attempt === 3 || !/ECONNRESET|socket/i.test(String(e.cause ?? e))) fail(`${path} failed after ${sent} requests: ${e.cause ?? e}`);
            retries++;
        }
    }
    if (response.status !== 200) fail(`${path} returned ${response.status}: ${text}`);
    return { text, ms: performance.now() - start };
}

for (let i = 0; !remote; i++) {
    if (await listening()) break;
    if (i > 1000) fail("workerd did not start");
    await new Promise(resolve => setTimeout(resolve, 10));
}
const loadMs = remote ? 0 : performance.now() - started;
const first = await request("/");

const parse = line => Object.fromEntries(line.trim().split(" ").slice(1).map(pair => pair.split("=")));
const latencies = [];
const sbrk = [];
for (let i = 1; i <= requests; i++) {
    const result = await request("/api");
    if (i === 1 && !result.text.includes('"orders":')) fail(`unexpected response ${result.text.slice(0, 200)}`);
    latencies.push(result.ms);
    if (i % 1000 === 0) {
        const stats = parse((await request("/stats")).text);
        sbrk.push(stats.sbrk_kb);
        console.log(`MEMORY phase=r${i} sbrk_kb=${stats.sbrk_kb} heap_kb=${stats.heap_kb} committed_kb=${stats.committed_kb}`);
    }
}

const stats = (await request("/stats")).text;
latencies.sort((a, b) => a - b);
const percentile = p => latencies[Math.min(latencies.length - 1, Math.floor(p * latencies.length))];
console.log(`${stats} load_ms=${loadMs.toFixed(0)} first_request_ms=${first.ms.toFixed(1)} ` +
    `latency_p50_ms=${percentile(0.5).toFixed(2)} latency_p99_ms=${percentile(0.99).toFixed(2)} latency_max_ms=${percentile(1).toFixed(1)} ` +
    `retries=${retries} sbrk_series_kb=${sbrk.join(",")}`);

stop();
console.log("PASSED");
process.exit(100);
