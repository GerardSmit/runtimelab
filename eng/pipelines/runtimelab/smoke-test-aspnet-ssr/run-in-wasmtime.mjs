// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Serves the application with "wasmtime serve", which calls the "wasi:http" handler that the component exports, and
// checks the routes through it, and that bodies stream both ways.
import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { request as httpRequest } from "node:http";
import { fileURLToPath } from "node:url";
import { checkRoutes } from "./check-routes.mjs";

const module = fileURLToPath(new URL("./AspNetSsrSmokeTest.wasm", import.meta.url));
// The application has more functions than the default limits of the pool that "wasmtime serve" allocates instances from.
// The host of ASP.NET Core needs its content root, "/", to exist.
const root = fileURLToPath(new URL(".", import.meta.url));
const host = spawn("wasmtime", ["serve", "-S", "cli", "-O", "pooling-allocator=n", "--dir", `${root}::/`, "--addr", "127.0.0.1:0", module], { stdio: ["ignore", "pipe", "pipe"] });
let hostOutput = "";
let base;
try {
    base = await new Promise((resolve, reject) => {
        const onData = data => {
            hostOutput += data;
            const address = /Serving HTTP on (http:\/\/[\d.:]+)/.exec(hostOutput);
            if (address) resolve(address[1]);
        };
        host.stdout.on("data", onData);
        host.stderr.on("data", onData);
        host.on("error", reject);
        host.on("exit", code => reject(new Error(`wasmtime exited with ${code}`)));
        setTimeout(() => reject(new Error("wasmtime did not start in 60 seconds")), 60000).unref();
    });
} catch (error) {
    console.log(`${error}\n${hostOutput}\nFAILED`);
    host.kill();
    process.exit(1);
}

let ok = true;
const check = (condition, message) => {
    console.log(`${condition ? "ok" : "Failed"}: ${message}`);
    ok &&= condition;
};
const signal = AbortSignal.timeout(120000);
try {
    ok = await checkRoutes((path, init) => fetch(base + path, { ...init, signal }));

    // The answer to the first part of the request body arrives before the second part is sent.
    const upload = await new Promise((resolve, reject) => {
        const request = httpRequest(`${base}/api/upload`, { method: "POST", signal }, response => {
            let text = "";
            let firstAnswer;
            response.on("data", data => {
                text += data;
                if (firstAnswer === undefined) {
                    firstAnswer = text;
                    request.end("second part");
                }
            });
            response.on("end", () => resolve({ status: response.statusCode, text, firstAnswer }));
            response.on("error", reject);
        });
        request.on("error", reject);
        request.write("first");
    });
    check(upload.status === 200 && upload.firstAnswer === "5\n" && upload.text === "5\n16\nend", `streamed request body ${JSON.stringify(upload)}`);

    // More than the buffers of the host hold.
    const data = randomBytes(5 * 1024 * 1024);
    const copy = await fetch(`${base}/api/copy`, { method: "POST", body: data, signal });
    const copied = Buffer.from(await copy.arrayBuffer());
    const hash = bytes => createHash("sha256").update(bytes).digest("hex");
    check(copy.status === 200 && hash(copied) === hash(data), `copy of ${data.length} bytes: ${copy.status}, ${copied.length} bytes`);

    const empty = await fetch(`${base}/api/copy`, { method: "POST", signal });
    check(empty.status === 200 && await empty.text() === "", `empty request body: ${empty.status}`);

    const head = await fetch(`${base}/api/head`, { method: "HEAD", signal });
    check(head.status === 200 && head.headers.get("content-length") === "1234", `HEAD: ${head.status} ${head.headers.get("content-length")}`);

    // An endpoint that throws after the response has started ends it with an error.
    const late = await fetch(`${base}/api/fail-late`, { signal }).then(response => response.text()).then(text => `a complete response: ${text}`, error => error);
    check(late instanceof TypeError, `/api/fail-late gave ${late}`);

    // The host still serves requests after the failures.
    const last = await fetch(`${base}/api/hello`, { signal });
    check(last.status === 200, `the request after the failures: ${last.status}`);
} catch (error) {
    check(false, error.stack);
}

host.removeAllListeners("exit");
host.kill();
if (!ok) console.log(`The output of wasmtime:\n${hostOutput}`);
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
