// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the published application in workerd, the runtime of Cloudflare Workers ("npm install workerd"), checks both
// routes, and prints what limits a Worker: the time workerd takes to load it (which includes compiling the module),
// the first request, and later requests. It runs twice: with the runtime started in the global scope
// ("workers-entry.mjs", where loading includes the start), and in the first request ("workers-entry-first-request.mjs").
// Usage: node run-in-workerd.mjs [path to workerd]; "WORKERD" can name it too.

import { spawn, spawnSync } from "node:child_process";
import { createServer } from "node:http";
import { connect } from "node:net";
import { readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

const workerd = process.argv[2] ?? process.env.WORKERD ?? "workerd";
const root = fileURLToPath(new URL(".", import.meta.url));

// The resource the "/fetch" route asks for.
const upstream = createServer((req, res) => res.end("x".repeat(1234)));
await new Promise(resolve => upstream.listen(0, "127.0.0.1", resolve));
const upstreamUrl = `http://127.0.0.1:${upstream.address().port}/data`;
const median = values => values.sort((a, b) => a - b)[values.length >> 1];

async function run(entry) {
    // The same configuration, with the Worker started from another module.
    const config = `workerd-${entry.replace(".mjs", "")}.capnp`;
    writeFileSync(root + config, readFileSync(root + "workerd.capnp", "utf8").replace('embed "workers-entry.mjs"', `embed "${entry}"`));

    const started = performance.now();
    const child = spawn(workerd, ["serve", config], { cwd: root, shell: process.platform === "win32", stdio: ["ignore", "pipe", "pipe"] });
    let log = "";
    child.stdout.on("data", data => log += data);
    child.stderr.on("data", data => log += data);
    const exited = new Promise(resolve => child.on("exit", resolve));

    const url = "http://127.0.0.1:8787";
    async function request(path) {
        const start = performance.now();
        const response = await fetch(url + path);
        const text = await response.text();
        return { status: response.status, text, ms: performance.now() - start };
    }

    // workerd listens once it has loaded (and compiled) the Worker; a connection does not start a request.
    for (let i = 0; ; i++) {
        const connected = await new Promise(resolve => {
            const socket = connect(8787, "127.0.0.1", () => { socket.destroy(); resolve(true); });
            socket.on("error", () => resolve(false));
        });
        if (connected) break;
        if (i > 1000) { console.log(log); console.log(`FAILED: workerd did not start ${entry}`); return false; }
        await new Promise(resolve => setTimeout(resolve, 10));
    }
    const loadMs = performance.now() - started;
    const first = await request("/");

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
    console.log(`RESULT host=workerd entry=${entry} load_ms=${loadMs.toFixed(0)} first_request_ms=${first.ms.toFixed(1)} hello_median_ms=${median(hello).toFixed(2)} fetch_median_ms=${median(fetches).toFixed(2)}`);
    console.log(summary);

    // On Windows, workerd runs under a shell, which does not pass the signal on.
    if (process.platform === "win32") spawnSync("taskkill", ["/F", "/T", "/PID", `${child.pid}`]);
    else child.kill();
    await exited;
    if (!ok) console.log(log);
    return ok;
}

let ok = await run("workers-entry.mjs");
ok = await run("workers-entry-first-request.mjs") && ok;

upstream.close();
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
