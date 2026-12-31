// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Opens the published Blazor template in a headless Chrome: node test-release-blazor.mjs <wwwroot> <Chrome>.
// The page only has its greeting when the application runs.
import { execFile } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { extname, join, normalize } from "node:path";
import { promisify } from "node:util";

const [root, chrome] = process.argv.slice(2);
const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".json": "application/json", ".wasm": "application/wasm", ".css": "text/css" };
const server = createServer(async (request, response) => {
    const path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    try {
        const content = await readFile(join(root, extname(path) ? path : "index.html"));
        response.writeHead(200, { "Content-Type": contentTypes[extname(path) || ".html"] ?? "application/octet-stream" }).end(content);
    } catch {
        response.writeHead(404).end();
    }
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

const profile = await mkdtemp(join(tmpdir(), "naot-release-blazor-"));
let page = "";
try {
    ({ stdout: page } = await promisify(execFile)(chrome, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-sandbox", `--user-data-dir=${profile}`,
        "--virtual-time-budget=60000", "--dump-dom", `http://127.0.0.1:${server.address().port}/`], { timeout: 120000, maxBuffer: 1 << 26 }));
} finally {
    server.close();
    await rm(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }).catch(() => { });
}

const passed = page.includes("Hello, world!");
if (!passed) {
    console.log(page.slice(0, 5000));
}
console.log(passed ? "PASSED" : "FAILED: the page does not have the greeting");
process.exit(passed ? 0 : 1);
