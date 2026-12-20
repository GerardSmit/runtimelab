// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Load test of the HTTP benchmark Worker, in local workerd or on Cloudflare. For each of /plaintext, /json and /compute
// it sends 200 warm-up requests (10 connections) and then 1000 requests (20 connections) with autocannon, and prints a
// RESULT line per endpoint, the isolate's /__stats (.NET builds) and a JSON summary.
//
// Local workerd ("workerd" is "npm install workerd", no Cloudflare login needed):
//   node run-bench.mjs --publish <publish dir of HttpBench> [--workerd <workerd executable>]
//   node run-bench.mjs --js [--workerd <workerd executable>]          (the JS baseline, js-worker.mjs)
//   CPU time is that of the workerd process while the 1000 requests run, divided by the requests.
// Cloudflare (a Worker deployed as "naot-llvm-test-*", see README.md):
//   node run-bench.mjs --url https://naot-llvm-test-httpbench-size.<account>.workers.dev --tail naot-llvm-test-httpbench-size
//   CPU time is the "cpuTime" of "wrangler tail --format json" for the measured requests (a sample, not every request).
// Options: --requests N (1000), --warmup N (200), --connections N (20), --runs N (1; the median of the runs is reported).
// "npm install" in this directory installs autocannon.

import { spawn, spawnSync } from "node:child_process";
import { connect } from "node:net";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import autocannon from "autocannon";
import { computeBody } from "./payload.mjs";

const args = process.argv.slice(2);
const option = name => { const i = args.indexOf(`--${name}`); return i < 0 ? undefined : args[i + 1]; };
const flag = name => args.includes(`--${name}`);
const here = fileURLToPath(new URL(".", import.meta.url));
const requests = +(option("requests") ?? 1000);
const warmup = +(option("warmup") ?? 200);
const connections = +(option("connections") ?? 20);
const runs = +(option("runs") ?? 1);
const port = 8789;

const remote = option("url");
const median = values => values.slice().sort((a, b) => a - b)[values.length >> 1];
const body = computeBody();
const endpoints = [
    { path: "/plaintext", method: "GET" },
    { path: "/json", method: "GET" },
    { path: "/compute", method: "POST", body, headers: { "content-type": "application/json" } },
];

// The CPU time of a process in ms.
function cpuMs(pid) {
    if (process.platform === "win32") {
        const result = spawnSync("powershell", ["-NoProfile", "-Command", `(Get-Process -Id ${pid}).TotalProcessorTime.TotalMilliseconds`], { encoding: "utf8" });
        return parseFloat(result.stdout);
    }
    const fields = readFileSync(`/proc/${pid}/stat`, "utf8").split(") ")[1].split(" ");
    return (+fields[11] + +fields[12]) * 10; // utime + stime, in clock ticks of 10 ms
}

async function waitForPort() {
    for (let i = 0; i < 3000; i++) {
        const connected = await new Promise(resolve => {
            const socket = connect(port, "127.0.0.1", () => { socket.destroy(); resolve(true); });
            socket.on("error", () => resolve(false));
        });
        if (connected) return;
        await new Promise(resolve => setTimeout(resolve, 10));
    }
    throw new Error("workerd did not start");
}

function load(url, endpoint, amount, connectionCount) {
    return autocannon({ url: url + endpoint.path + (endpoint.measured ? "?m=1" : ""), method: endpoint.method, body: endpoint.body, headers: endpoint.headers, connections: connectionCount, amount });
}

let workerd, base, started, loadMs;
if (remote) {
    base = remote.replace(/\/$/, "");
} else {
    const exe = option("workerd") ?? process.env.WORKERD ?? "workerd";
    const dir = flag("js") ? here : option("publish");
    if (!dir) throw new Error("Give --publish <dir>, --js or --url <url>.");
    base = `http://127.0.0.1:${port}`;
    started = performance.now();
    workerd = spawn(exe, ["serve", flag("js") ? "workerd-js.capnp" : "workerd.capnp"], { cwd: dir, shell: !exe.endsWith(".exe") && process.platform === "win32", stdio: ["ignore", "pipe", "pipe"] });
    workerd.stdout.on("data", () => { });
    workerd.stderr.on("data", data => process.stderr.write(data));
    await waitForPort();
    loadMs = performance.now() - started;
}

// wrangler tail of the Worker, for the CPU time of each request.
const tailed = [];
let tail;
if (option("tail")) {
    tail = spawn("wrangler", ["tail", option("tail"), "--format", "json"], { shell: process.platform === "win32", stdio: ["ignore", "pipe", "pipe"] });
    // The events are pretty-printed: an event starts with "{" and ends with "}" in the first column.
    let buffer = "", event = "";
    tail.stdout.on("data", data => {
        buffer += data;
        let newline;
        while ((newline = buffer.indexOf("\n")) >= 0) {
            const line = buffer.slice(0, newline).replace(/\r$/, "");
            buffer = buffer.slice(newline + 1);
            if (line === "{") event = line + "\n";
            else if (event !== "") event += line + "\n";
            if (line === "}" && event !== "") {
                try { tailed.push(JSON.parse(event)); } catch { }
                event = "";
            }
        }
    });
    tail.stderr.on("data", () => { });
    await new Promise(resolve => setTimeout(resolve, 8000)); // until the tail is attached
}

const first = performance.now();
const firstResponse = await fetch(base + "/plaintext");
await firstResponse.text();
const firstMs = performance.now() - first;
const firstCpu = workerd ? cpuMs(workerd.pid) : undefined;

const results = [];
for (const endpoint of endpoints) {
    const samples = [];
    for (let run = 0; run < runs; run++) {
        endpoint.measured = false;
        await load(base, endpoint, warmup, 10);
        endpoint.measured = true;
        const before = workerd ? cpuMs(workerd.pid) : 0;
        const loadStart = performance.now();
        const result = await load(base, endpoint, requests, connections);
        const seconds = (performance.now() - loadStart) / 1000;
        // The process CPU time has a resolution of about 15 ms, so the runs' totals are divided, not each run's.
        const cpu = workerd ? cpuMs(workerd.pid) - before : undefined;
        samples.push({
            p50: result.latency.p50, p90: result.latency.p90, p99: result.latency.p99, rps: requests / seconds,
            errors: result.errors + result.timeouts + result.non2xx, cpu,
        });
    }
    const pick = key => median(samples.map(s => s[key]));
    results.push({
        endpoint: endpoint.path, p50: pick("p50"), p90: pick("p90"), p99: pick("p99"), rps: pick("rps"),
        errors: samples.reduce((sum, s) => sum + s.errors, 0), cpuPerRequestMs: workerd ? samples.reduce((sum, s) => sum + s.cpu, 0) / (runs * requests) : undefined,
    });
    const line = results.at(-1);
    console.log(`RESULT endpoint=${line.endpoint} p50_ms=${line.p50} p90_ms=${line.p90} p99_ms=${line.p99} errors=${line.errors}` +
        (workerd ? ` cpu_ms_per_request=${line.cpuPerRequestMs.toFixed(2)}` : ""));
}

let stats;
if (!flag("js")) {
    const response = await fetch(base + "/__stats");
    stats = response.status === 200 ? await response.json() : undefined;
    if (stats) console.log(`STATS ${JSON.stringify(stats)}`);
}

if (tail) {
    await new Promise(resolve => setTimeout(resolve, 5000)); // the tail is a little behind
    tail.kill();
    if (process.platform === "win32") spawnSync("taskkill", ["/F", "/T", "/PID", `${tail.pid}`]);
    for (const endpoint of endpoints) {
        const cpu = tailed.filter(e => e.event?.request?.url?.includes(`${endpoint.path}?m=1`)).map(e => e.cpuTime ?? 0).sort((a, b) => a - b);
        const outcomes = [...new Set(tailed.map(e => e.outcome))].join(",");
        const q = p => cpu[Math.min(cpu.length - 1, Math.floor(cpu.length * p))];
        console.log(`TAIL endpoint=${endpoint.path} sampled=${cpu.length} cpu_p50_ms=${q(0.5)} cpu_p90_ms=${q(0.9)} cpu_p99_ms=${q(0.99)} over_10ms=${cpu.filter(x => x > 10).length} outcomes=${outcomes}`);
    }
}

console.log("SUMMARY " + JSON.stringify({ base, loadMs, firstRequestMs: firstMs, firstRequestCpuMs: firstCpu, results, stats }));

if (workerd) {
    // On Windows, workerd may run under a shell, which does not pass the signal on.
    if (process.platform === "win32") spawnSync("taskkill", ["/F", "/T", "/PID", `${workerd.pid}`]);
    else workerd.kill();
}
process.exit(0);
