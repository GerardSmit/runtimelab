// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the published application in workerd, the runtime of Cloudflare Workers ("npm install workerd"), checks the
// routes, including concurrent requests that await timers, and prints what limits a Worker: the time workerd takes to
// load it (which includes compiling the module), the first request, and later requests. It runs twice: with the
// runtime started in the global scope ("workers-entry.mjs", where loading includes the start), and in the first request
// ("workers-entry-first-request.mjs").
// Usage: node run-in-workerd.mjs [path to workerd]; "WORKERD" can name it too.

import { spawn, spawnSync } from "node:child_process";
import { createServer } from "node:http";
import { connect } from "node:net";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

const workerd = process.argv[2] ?? process.env.WORKERD ?? "workerd";
// On Windows, a name without a path or a ".cmd" shim (npm installs one) needs a shell; an ".exe" runs without one, and
// is stopped directly: a shell that is stopped can leave it running.
const shell = process.platform === "win32" && !workerd.toLowerCase().endsWith(".exe");
const root = fileURLToPath(new URL(".", import.meta.url));

// The resource the "/fetch" route asks for.
const upstream = createServer((req, res) => res.end("x".repeat(1234)));
await new Promise(resolve => upstream.listen(0, "127.0.0.1", resolve));
const upstreamUrl = `http://127.0.0.1:${upstream.address().port}/data`;
const median = values => values.sort((a, b) => a - b)[values.length >> 1];
// An application published with culture data (InvariantGlobalization=false) has the ICU data next to it.
const withCultureData = existsSync(root + "icudt.dat");

async function run(entry) {
    // The same configuration, with the Worker started from another module.
    const config = `workerd-${entry.replace(".mjs", "")}.capnp`;
    writeFileSync(root + config, readFileSync(root + "workerd.capnp", "utf8").replace('embed "workers-entry.mjs"', `embed "${entry}"`));

    const started = performance.now();
    const child = spawn(workerd, ["serve", config], { cwd: root, shell, stdio: ["ignore", "pipe", "pipe"] });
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
    // Invariant globalization finds no other cultures; with culture data, the values are formatted for them.
    const culture = await request("/culture");
    console.log(`Culture: ${culture.text}`);
    if (culture.status !== 200 || (withCultureData
        ? !culture.text.endsWith("|1.234,50|2026\u5e7412\u670821\u65e5\u6708\u66dc\u65e5")
        : culture.text !== "|invariant")) {
        console.log(`Failed: unexpected result of /culture ${withCultureData ? "with" : "without"} culture data: ${culture.status} ${culture.text}`);
        ok = false;
    }
    const fetches = [];
    let summary = "";
    for (let i = 0; i < 20; i++) {
        const result = await request(`/fetch?url=${encodeURIComponent(upstreamUrl)}`);
        summary = result.text;
        ok &&= result.status === 200 && summary.includes('"Length":1234');
        fetches.push(result.ms);
    }
    // A timer that is due after its request has ended runs at the start of the next request (not after its delay again).
    ok = (await request("/bg?ms=400")).text === "Started" && ok;
    await new Promise(resolve => setTimeout(resolve, 800));
    const hold = await request("/hold?ms=1000");
    const offset = Number(hold.text.replace("fired=", ""));
    console.log(`Overdue timer: ${hold.text} ms after the start of the request`);
    if (hold.status !== 200 || !(offset < 150)) {
        console.log(`Failed: the overdue timer did not run at the start of the next request: ${hold.text}`);
        ok = false;
    }
    // Concurrent requests that await timers: each waits for a timer that another request may have replaced (or that
    // belongs to a request that has ended), and Workers cancel a request whose timer never fires as hung.
    for (let round = 0; round < 5; round++) {
        const results = await Promise.all(Array.from({ length: 20 }, (_, i) => request(`/delay?ms=${5 + (i * 7) % 40}`)));
        const failed = results.filter(r => r.status !== 200 || r.text !== "Delayed");
        if (failed.length > 0) {
            console.log(`Failed: ${failed.length} of 20 concurrent requests to /delay failed in round ${round}: ${failed[0].status} ${failed[0].text}`);
            ok = false;
            break;
        }
    }
    console.log(`RESULT host=workerd entry=${entry} load_ms=${loadMs.toFixed(0)} first_request_ms=${first.ms.toFixed(1)} hello_median_ms=${median(hello).toFixed(2)} fetch_median_ms=${median(fetches).toFixed(2)}`);
    console.log(summary);

    // A shell does not pass the signal on.
    if (shell) spawnSync("taskkill", ["/F", "/T", "/PID", `${child.pid}`]);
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
