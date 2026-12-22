// Runs the application in wasmtime (WASMTIME_P3, or the one on the path) and answers it on standard input, but only after
// the application wrote "TIMER": it does while it waits for the input, so a read that blocks the event loop never ends.
// Usage: node run-stdin.mjs <component.wasm>
import { spawn } from "node:child_process";
import { argv, env, exit } from "node:process";

const wasmtime = spawn(env.WASMTIME_P3 || "wasmtime", ["run", "-W", "timeout=60s", argv[2], "stdin"], { stdio: ["pipe", "pipe", "inherit"] });
let output = "";
let answered = false;
wasmtime.stdout.on("data", data => {
    output += data;
    process.stdout.write(data);
    if (!answered && output.includes("TIMER")) {
        answered = true;
        wasmtime.stdin.write("hel");
        setTimeout(() => wasmtime.stdin.end("lo\nsecond line\nlast"), 50);
    }
});
wasmtime.on("error", error => { console.error(error); exit(1); });
wasmtime.on("close", code => exit(code ?? 1));
