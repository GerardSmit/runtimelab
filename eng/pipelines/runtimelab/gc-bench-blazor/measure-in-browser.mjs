// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Serves the published application and drives it in a headless Chrome, through the DevTools protocol,
// and reports the size of the WebAssembly memory and the JS heap after startup and after the grid page
// has re-rendered its table. Pass "--no-grid" to measure only startup.
// Set "CHROME_PATH" if Chrome is not found.

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { delimiter, extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("./wwwroot", import.meta.url));
const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".json": "application/json", ".wasm": "application/wasm" };

const server = createServer(async (request, response) => {
    let path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    // The routes of the application are all served by its page.
    if (!extname(path)) {
        path = "index.html";
    }
    try {
        const content = await readFile(join(root, path));
        response.writeHead(200, { "Content-Type": contentTypes[extname(path)] ?? "application/octet-stream" });
        response.end(content);
    } catch {
        response.writeHead(404);
        response.end();
    }
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const url = `http://127.0.0.1:${server.address().port}/`;

function findChrome() {
    if (process.env.CHROME_PATH) {
        return process.env.CHROME_PATH;
    }
    const candidates = process.platform === "win32"
        ? [process.env.PROGRAMFILES, process.env["PROGRAMFILES(X86)"], process.env.LOCALAPPDATA]
            .filter(Boolean).map(dir => join(dir, "Google", "Chrome", "Application", "chrome.exe"))
        : ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"]
            .flatMap(name => process.env.PATH.split(delimiter).map(dir => join(dir, name)))
            .concat("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome");
    const chrome = candidates.find(existsSync);
    if (!chrome) {
        throw new Error("Chrome not found, set CHROME_PATH");
    }
    return chrome;
}

const profile = await mkdtemp(join(tmpdir(), "blazor-gc-bench-"));
const chrome = spawn(findChrome(), [
    "--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`,
    "--no-first-run", "--no-sandbox", "--disable-gpu", "about:blank",
], { stdio: ["ignore", "ignore", "pipe"] });

const endpoint = await new Promise((resolve, reject) => {
    let output = "";
    chrome.stderr.on("data", data => {
        output += data;
        const match = output.match(/DevTools listening on (ws:\S+)/);
        if (match) {
            resolve(match[1]);
        }
    });
    chrome.on("error", reject);
    chrome.on("exit", () => reject(new Error(`Chrome exited:\n${output}`)));
});

const socket = new WebSocket(endpoint);
await new Promise((resolve, reject) => {
    socket.onopen = resolve;
    socket.onerror = reject;
});

let lastId = 0;
const pending = new Map();
socket.onmessage = event => {
    const message = JSON.parse(event.data);
    if (message.id) {
        const { resolve, reject } = pending.get(message.id);
        pending.delete(message.id);
        message.error ? reject(new Error(message.error.message)) : resolve(message.result);
    } else if (message.method === "Runtime.consoleAPICalled") {
        console.log(`[browser] ${message.params.args.map(arg => arg.value ?? arg.description).join(" ")}`);
    } else if (message.method === "Runtime.exceptionThrown") {
        const details = message.params.exceptionDetails;
        console.log(`[browser] ${details.exception?.description ?? details.text}`);
    }
};

function send(method, params = {}, sessionId = undefined) {
    const id = ++lastId;
    socket.send(JSON.stringify({ id, method, params, sessionId }));
    return new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
}

const { targetId } = await send("Target.createTarget", { url: "about:blank" });
const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
await send("Runtime.enable", {}, sessionId);

async function evaluate(expression) {
    const { result } = await send("Runtime.evaluate", { expression, returnByValue: true }, sessionId);
    return result.value;
}

async function waitFor(description, expression) {
    const deadline = Date.now() + 60_000;
    while (!await evaluate(expression)) {
        if (Date.now() > deadline) {
            console.log(await evaluate("document.body.innerHTML"));
            throw new Error(`Timed out waiting for ${description}`);
        }
        await new Promise(resolve => setTimeout(resolve, 100));
    }
    console.log(`OK: ${description}`);
}

const click = selector => evaluate(`document.querySelector('${selector}').click()`);
const textOf = selector => `document.querySelector('${selector}')?.textContent`;

// Remember every WebAssembly memory the page creates or imports, to read its size later.
await send("Page.enable", {}, sessionId);
await send("Page.addScriptToEvaluateOnNewDocument", { source: `
    globalThis.__wasmMemories = [];
    const remember = result => {
        const instance = result.instance ?? result;
        for (const value of Object.values(instance.exports ?? {})) {
            if (value instanceof WebAssembly.Memory && !__wasmMemories.includes(value)) __wasmMemories.push(value);
        }
        return result;
    };
    const instantiate = WebAssembly.instantiate, instantiateStreaming = WebAssembly.instantiateStreaming;
    WebAssembly.instantiate = (...args) => instantiate(...args).then(remember);
    WebAssembly.instantiateStreaming = (...args) => instantiateStreaming(...args).then(remember);
    WebAssembly.Memory = new Proxy(WebAssembly.Memory, {
        construct(target, args) { const m = Reflect.construct(target, args); __wasmMemories.push(m); return m; },
    });
` }, sessionId);
await send("Performance.enable", {}, sessionId);

async function reportMemory(phase) {
    const wasmBytes = await evaluate("__wasmMemories.reduce((sum, m) => sum + m.buffer.byteLength, 0)");
    const { metrics } = await send("Performance.getMetrics", {}, sessionId);
    const metric = name => metrics.find(m => m.name === name)?.value ?? 0;
    console.log(`MEMORY phase=${phase} wasm_kb=${Math.round(wasmBytes / 1024)} js_heap_used_kb=${Math.round(metric("JSHeapUsedSize") / 1024)} js_heap_total_kb=${Math.round(metric("JSHeapTotalSize") / 1024)}`);
}

let exitCode = 1;
try {
    const start = Date.now();
    await send("Page.navigate", { url }, sessionId);
    await waitFor("the home page", `${textOf("h1")} === 'Hello, Blazor!'`);
    console.log(`STARTUP ms=${Date.now() - start}`);
    await reportMemory("startup");

    if (!process.argv.includes("--no-grid")) {
        await click('a[href="grid"]');
        await waitFor("the grid page", `${textOf("h1")} === 'Grid'`);
        await click("button");
        const deadline = Date.now() + 600_000;
        while (!(await evaluate(`${textOf("#result")}?.startsWith('RESULT')`)) && Date.now() < deadline) {
            await new Promise(resolve => setTimeout(resolve, 200));
        }
        console.log(await evaluate(textOf("#result")));
        await reportMemory("grid");
    }

    console.log("PASSED");
    exitCode = 100;
} catch (error) {
    console.log(`FAILED: ${error.message}`);
} finally {
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    await send("Browser.close").catch(() => chrome.kill());
    await exited;
    await rm(profile, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
    server.close();
}
process.exit(exitCode);
