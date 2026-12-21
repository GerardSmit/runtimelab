// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the published Worker in workerd, the runtime of Cloudflare Workers, with the configuration the publish wrote
// ("workerd.capnp"), and checks the routes of the application through its fetch handler.
// Usage: node run-in-workerd.mjs [path to workerd]; "WORKERD" can name it too.
import { spawn, spawnSync } from "node:child_process";
import { connect } from "node:net";
import { fileURLToPath } from "node:url";
import { checkRoutes } from "./check-routes.mjs";

const workerd = process.argv[2] ?? process.env.WORKERD ?? "workerd";
// On Windows, a name without a path or a ".cmd" shim (npm installs one) needs a shell; an ".exe" runs without one, and
// is stopped directly: a shell that is stopped can leave it running.
const shell = process.platform === "win32" && !workerd.toLowerCase().endsWith(".exe");
const root = fileURLToPath(new URL(".", import.meta.url));

const child = spawn(workerd, ["serve", "workerd.capnp"], { cwd: root, shell, stdio: ["ignore", "pipe", "pipe"] });
let log = "";
child.stdout.on("data", data => log += data);
child.stderr.on("data", data => log += data);
const exited = new Promise(resolve => child.on("exit", resolve));

let ok = false;
for (let i = 0; ; i++) {
    const connected = await new Promise(resolve => {
        const socket = connect(8787, "127.0.0.1", () => { socket.destroy(); resolve(true); });
        socket.on("error", () => resolve(false));
    });
    if (connected) break;
    if (i > 1000) { console.log("Failed: workerd did not start"); break; }
    await new Promise(resolve => setTimeout(resolve, 10));
}

try {
    const start = performance.now();
    const first = await fetch("http://127.0.0.1:8787/api/hello");
    console.log(`First request (starts the runtime and the host): ${first.status} ${await first.text()} in ${(performance.now() - start).toFixed(0)} ms`);
    ok = await checkRoutes((path, init) => fetch(`http://127.0.0.1:8787${path}`, init));
} catch (err) {
    console.log(`Failed: ${err}`);
}

// A shell does not pass the signal on.
if (shell) spawnSync("taskkill", ["/F", "/T", "/PID", `${child.pid}`]);
else child.kill();
await exited;
if (!ok) console.log(log);
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
