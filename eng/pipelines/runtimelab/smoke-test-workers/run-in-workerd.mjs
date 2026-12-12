// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the published application in workerd, the runtime of Cloudflare Workers ("npm install workerd"), checks the
// routes, including concurrent requests that await timers, and prints what limits a Worker: the time workerd takes to
// load it (which includes compiling the module), the first request (which starts the .NET runtime and runs Main), and later requests.
// Usage: node run-in-workerd.mjs [path to workerd]; "WORKERD" can name it too.

import { spawn } from "node:child_process";
import { createServer } from "node:http";
import { connect } from "node:net";
import { fileURLToPath } from "node:url";

const workerd = process.argv[2] ?? process.env.WORKERD ?? "workerd";
const root = fileURLToPath(new URL(".", import.meta.url));

// The resource the "/fetch" route asks for.
const upstream = createServer((req, res) => res.end("x".repeat(1234)));
await new Promise(resolve => upstream.listen(0, "127.0.0.1", resolve));
const upstreamUrl = `http://127.0.0.1:${upstream.address().port}/data`;

const started = performance.now();
const child = spawn(workerd, ["serve", "workerd.capnp"], { cwd: root, shell: process.platform === "win32", stdio: ["ignore", "pipe", "pipe"] });
let log = "";
child.stdout.on("data", data => log += data);
child.stderr.on("data", data => log += data);

const url = "http://127.0.0.1:8787";
async function request(path) {
    const start = performance.now();
    const response = await fetch(url + path);
    const text = await response.text();
    return { status: response.status, text, ms: performance.now() - start };
}

// workerd listens once it has loaded (and compiled) the Worker; a connection does not start the runtime.
for (let i = 0; ; i++) {
    const connected = await new Promise(resolve => {
        const socket = connect(8787, "127.0.0.1", () => { socket.destroy(); resolve(true); });
        socket.on("error", () => resolve(false));
    });
    if (connected) break;
    if (i > 1000) { console.log(log); console.log("FAILED: workerd did not start"); process.exit(1); }
    await new Promise(resolve => setTimeout(resolve, 10));
}
const loadMs = performance.now() - started;
// The first request starts the .NET runtime and runs Main.
const first = await request("/");
const median = values => values.sort((a, b) => a - b)[values.length >> 1];

let ok = first.status === 200 && first.text === "Hello from .NET";
const hello = [];
for (let i = 0; i < 50; i++) {
    const result = await request("/");
    ok &&= result.status === 200 && result.text === "Hello from .NET";
    hello.push(result.ms);
}
const fetches = [];
let summary = "";
for (let i = 0; i < 20; i++) {
    const result = await request(`/fetch?url=${encodeURIComponent(upstreamUrl)}`);
    summary = result.text;
    ok &&= result.status === 200 && summary.includes('"Length":1234');
    fetches.push(result.ms);
}
// Concurrent requests that await timers: each waits for a timer that another request may have replaced (or that belongs
// to a request that has ended), and Workers cancel a request whose timer never fires as hung.
for (let round = 0; round < 5; round++) {
    const results = await Promise.all(Array.from({ length: 20 }, (_, i) => request(`/delay?ms=${5 + (i * 7) % 40}`)));
    const failed = results.filter(r => r.status !== 200 || r.text !== "Delayed");
    if (failed.length > 0) {
        console.log(`Failed: ${failed.length} of 20 concurrent requests to /delay failed in round ${round}: ${failed[0].status} ${failed[0].text}`);
        ok = false;
        break;
    }
}
console.log(`RESULT host=workerd load_ms=${loadMs.toFixed(0)} first_request_ms=${first.ms.toFixed(1)} hello_median_ms=${median(hello).toFixed(2)} fetch_median_ms=${median(fetches).toFixed(2)}`);
console.log(summary);

child.kill();
upstream.close();
if (!ok) console.log(log);
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
